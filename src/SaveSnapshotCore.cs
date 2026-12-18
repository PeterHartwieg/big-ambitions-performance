using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;

namespace CityPerformance
{
    // Pure, Unity-free reference-identity cache for proven-isolated, unmodified subtrees
    // (such as untouched BuildingRegistrations). Guarantees byte-for-byte Odin parity by
    // refusing to cache any subtree with inbound or outbound reference aliases.
    public sealed class SaveSnapshotCache
    {
        private sealed class Identity : IEqualityComparer<object>
        {
            public static readonly Identity Instance = new Identity();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }

        internal sealed class Entry
        {
            public object Clone;
            public int SubtreeObjects;
            public long SubtreeElements;
        }

        private readonly Dictionary<object, Entry> entries = new Dictionary<object, Entry>(Identity.Instance);
        private readonly HashSet<object> dirty = new HashSet<object>(Identity.Instance);
        private readonly Func<object, bool> eligible;

        public SaveSnapshotCache(Func<object, bool> isEligibleRoot = null)
        {
            eligible = isEligibleRoot;
        }

        public int CachedCount => entries.Count;
        public long Hits { get; private set; }
        public long Misses { get; private set; }
        public long Disqualified { get; private set; }

        public bool IsEligible(object root) => root != null && eligible != null && eligible(root);

        public void MarkDirty(object root)
        {
            if (root == null) return;
            entries.Remove(root);
            dirty.Add(root);
        }

        public void InvalidateAll()
        {
            entries.Clear();
            dirty.Clear();
        }

        public void InvalidateWhere(Predicate<object> match)
        {
            if (match == null || entries.Count == 0) return;
            var remove = new List<object>();
            foreach (var key in entries.Keys)
                if (match(key)) remove.Add(key);
            for (int i = 0; i < remove.Count; i++) entries.Remove(remove[i]);
        }

        public void ClearDirtyFlags()
        {
            dirty.Clear();
        }

        internal bool TryGet(object root, out Entry entry)
        {
            if (root == null || dirty.Contains(root) || !entries.TryGetValue(root, out entry))
            {
                entry = null;
                return false;
            }
            Hits++;
            return true;
        }

        internal void Store(object root, object clone, int subtreeObjects, long subtreeElements)
        {
            if (root == null || clone == null || dirty.Contains(root)) return;
            entries[root] = new Entry { Clone = clone, SubtreeObjects = subtreeObjects, SubtreeElements = subtreeElements };
            Misses++;
        }

        internal void RecordDisqualified() => Disqualified++;

        public void Prune(ICollection<object> liveRoots)
        {
            if (entries.Count == 0) return;
            if (liveRoots == null || liveRoots.Count == 0) { entries.Clear(); return; }
            var keep = new HashSet<object>(liveRoots, Identity.Instance);
            var dead = new List<object>();
            foreach (var key in entries.Keys)
                if (!keep.Contains(key)) dead.Add(key);
            for (int i = 0; i < dead.Count; i++) entries.Remove(dead[i]);
        }
    }

    // Main-thread capture only. Plans contain metadata, never live game objects.
    // Every reachable reference object is deep-cloned with MemberwiseClone (never invoking constructors)
    // and tracked by exact reference identity so Odin ReferenceNode output stays byte-identical.
    public sealed class SaveSnapshotSchema
    {
        internal sealed class TypeEntry
        {
            public readonly Type Type;
            public readonly bool IsAtomic;
            public readonly bool IsInline;
            public readonly bool IsPureLeaf;
            public readonly Func<object, object> LeafCloner;
            public readonly Func<SaveSnapshotCopy, object, object> Plan;

            public TypeEntry(Type type, bool isAtomic, bool isInline, bool isPureLeaf, Func<object, object> leafCloner, Func<SaveSnapshotCopy, object, object> plan)
            {
                Type = type; IsAtomic = isAtomic; IsInline = isInline; IsPureLeaf = isPureLeaf; LeafCloner = leafCloner; Plan = plan;
            }
        }

        private readonly Func<Type, FieldInfo[]> fields;
        private readonly Func<ConstructorInfo, bool> isUnpatchedCtor;
        private readonly Dictionary<Type, bool> inline = new Dictionary<Type, bool>();
        private readonly HashSet<Type> observed = new HashSet<Type>();
        private readonly HashSet<Type> verifiedComparers = new HashSet<Type>();
        private readonly HashSet<Type> planning = new HashSet<Type>();
        private readonly Type traceRoot;
        private readonly Dictionary<Type, Func<SaveSnapshotCopy, object, object>> plans = new Dictionary<Type, Func<SaveSnapshotCopy, object, object>>();
        private readonly Dictionary<Type, Delegate> typedLeafCloners = new Dictionary<Type, Delegate>();
        private readonly Dictionary<Type, Func<object, object>> objLeafCloners = new Dictionary<Type, Func<object, object>>();
        private readonly Dictionary<Type, TypeEntry> entries = new Dictionary<Type, TypeEntry>();
        internal sealed class RefBufferPool
        {
            public int[] Buckets;
            public object Entries;
        }
        private readonly HashSet<Type> pureLeaves = new HashSet<Type>();
        internal int LastRefCount;
        internal RefBufferPool PooledRefBuffers;
        public void ClearPooledBuffers() { System.Threading.Interlocked.Exchange(ref PooledRefBuffers, null); LastRefCount = 0; }
        private static readonly ConstructorInfo objectCtor = typeof(object).GetConstructor(Type.EmptyTypes);
        private static readonly MethodInfo memberwiseClone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Func<object, object> shallowCopy = CreateShallowCopy();
        public static readonly Assembly DynamicMethodHostAssembly =
            new DynamicMethod("SaveSnapshotHostProbe", typeof(void), Type.EmptyTypes, true).Module.Assembly;

        private static Func<object, object> CreateShallowCopy()
        {
            var method = new DynamicMethod("SaveSnapshotShallowCopy", typeof(object), new[] { typeof(object) }, typeof(SaveSnapshotSchema), true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, memberwiseClone);
            il.Emit(OpCodes.Ret);
            return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
        }

        public SaveSnapshotSchema(Func<Type, FieldInfo[]> fields, Type traceRoot = null, Func<ConstructorInfo, bool> isUnpatchedCtor = null)
        {
            this.fields = fields;
            this.traceRoot = traceRoot;
            this.isUnpatchedCtor = isUnpatchedCtor;
        }

        private bool IsSafeTrivialDefaultCtor(ConstructorInfo ctor)
        {
            if (ctor == null || ctor.DeclaringType == null || ctor.DeclaringType.BaseType != typeof(object)) return false;
            if (isUnpatchedCtor != null && !isUnpatchedCtor(ctor)) return false;
            var body = ctor.GetMethodBody();
            var il = body?.GetILAsByteArray();
            // Exact `ldarg.0; call object::.ctor(); ret` (7 bytes) with resolved metadata token == object::.ctor.
            if (il == null || il.Length != 7 || il[0] != 0x02 || il[1] != 0x28 || il[6] != 0x2A) return false;
            try
            {
                int token = il[2] | (il[3] << 8) | (il[4] << 16) | (il[5] << 24);
                return ctor.Module.ResolveMethod(token) == objectCtor;
            }
            catch { return false; }
        }

        internal Func<T, T> GetTypedLeafCloner<T>() where T : class =>
            typedLeafCloners.TryGetValue(typeof(T), out var d) ? d as Func<T, T> : null;

        public int PlanCount => plans.Count;
        public int Revision => plans.Count + inline.Count + observed.Count;
        public IEnumerable<Type> PlannedTypes => plans.Keys;
        public IEnumerable<Type> WarmTypes => plans.Keys.Concat(inline.Where(p => p.Key.IsValueType).Select(p => p.Key)).Concat(observed).Distinct();
        internal void Observe(Type type) { observed.Add(type); }

        internal bool IsPureLeaf(Type t)
        {
            if (pureLeaves.Contains(t)) return true;
            if (planning.Contains(t)) return false;
            if (!plans.ContainsKey(t) && UsesFieldPlan(t) && !t.IsAbstract && !t.IsInterface && !t.IsValueType && !t.IsPointer && !t.IsByRef)
                Plan(t);
            return pureLeaves.Contains(t);
        }

        internal TypeEntry EntryFor(Type type)
        {
            if (entries.TryGetValue(type, out var entry)) return entry;
            observed.Add(type);
            if (Atomic(type))
            {
                entry = new TypeEntry(type, true, true, false, null, null);
                entries[type] = entry;
                return entry;
            }
            if (Inline(type))
            {
                entry = new TypeEntry(type, false, true, false, null, null);
                entries[type] = entry;
                return entry;
            }
            var plan = Plan(type);
            objLeafCloners.TryGetValue(type, out var leafCloner);
            entry = new TypeEntry(type, false, false, pureLeaves.Contains(type), leafCloner ?? shallowCopy, plan);
            entries[type] = entry;
            return entry;
        }

        public static bool UsesFieldPlan(Type t) => !Atomic(t) && !t.IsArray && !IsContainer(t) &&
            !(t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Tuple<,>) || t.GetGenericTypeDefinition() == typeof(ValueTuple<,>)));
        internal static object CloneBox(object value) => shallowCopy(value);
        public static bool Atomic(Type t) => t.IsPrimitive && t != typeof(IntPtr) && t != typeof(UIntPtr) || t.IsEnum ||
            t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(TimeSpan) || t == typeof(Guid);

        internal bool Inline(Type t)
        {
            if (Atomic(t)) { observed.Add(t); return true; }
            if (inline.TryGetValue(t, out bool result)) return result;
            inline[t] = false;
            if (!t.IsValueType || t.IsPointer || t.IsByRef || t == typeof(IntPtr) || t == typeof(UIntPtr)) return false;
            RefuseSpecialRecord(t);
            // Only audited records (or nullable/value tuples) can bypass the graph copier.
            if (Nullable.GetUnderlyingType(t) == null && !(t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ValueTuple<,>)) && fields(t) == null)
                throw new NotSupportedException("Unknown snapshot value: " + t.FullName);
            result = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).All(f => Inline(f.FieldType));
            inline[t] = result; return result;
        }

        internal Func<SaveSnapshotCopy, object, object> Plan(Type t)
        {
            if (plans.TryGetValue(t, out var existing)) return existing;
            RefuseSpecialRecord(t);
            if (!planning.Add(t))
                return (copy, source) => Plan(t)(copy, source);
            try
            {
                Func<SaveSnapshotCopy, object, object> plan;
                if (t.IsArray)
                {
                    if (t.GetArrayRank() != 1 || t != t.GetElementType().MakeArrayType()) throw new NotSupportedException("Only zero-based vectors are supported");
                    var elemType = t.GetElementType();
                    string arrayMethod = Inline(elemType) ? nameof(InlineArrayPlan)
                        : (!elemType.IsAbstract && !elemType.IsInterface && !elemType.IsValueType && UsesFieldPlan(elemType) && IsPureLeaf(elemType)) ? nameof(PureLeafArrayPlan)
                        : nameof(RefArrayPlan);
                    plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(arrayMethod, BindingFlags.Static | BindingFlags.NonPublic)
                        .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                }
                else if (IsContainer(t))
                {
                    var d = t.GetGenericTypeDefinition();
                    if (d == typeof(List<>))
                    {
                        var elemType = t.GenericTypeArguments[0];
                        string listMethod;
                        if (Inline(elemType)) listMethod = nameof(InlineListPlan);
                        else if (!elemType.IsAbstract && !elemType.IsInterface && !elemType.IsValueType && UsesFieldPlan(elemType) && IsPureLeaf(elemType))
                            listMethod = nameof(PureLeafListPlan);
                        else listMethod = nameof(ListPlan);
                        plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(listMethod, BindingFlags.Static | BindingFlags.NonPublic)
                            .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                    else if (d == typeof(Queue<>))
                    {
                        var elemType = t.GenericTypeArguments[0];
                        string qMethod = Inline(elemType) ? nameof(InlineQueuePlan) : nameof(QueuePlan);
                        plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(qMethod, BindingFlags.Static | BindingFlags.NonPublic)
                            .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                    else if (d == typeof(Dictionary<,>))
                    {
                        bool inlineK = Inline(t.GenericTypeArguments[0]);
                        bool inlineV = Inline(t.GenericTypeArguments[1]);
                        string dictMethod = inlineK && inlineV ? nameof(InlineInlineDictionaryPlan)
                            : inlineK ? nameof(InlineRefDictionaryPlan)
                            : inlineV ? nameof(RefInlineDictionaryPlan)
                            : nameof(DictionaryPlan);
                        plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(dictMethod, BindingFlags.Static | BindingFlags.NonPublic)
                            .MakeGenericMethod(t.GenericTypeArguments).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                    else if (d == typeof(Stack<>))
                    {
                        var elemType = t.GenericTypeArguments[0];
                        string stackMethod = Inline(elemType) ? nameof(InlineStackPlan) : nameof(StackPlan);
                        plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(stackMethod, BindingFlags.Static | BindingFlags.NonPublic)
                            .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                    else
                    {
                        var elemType = t.GenericTypeArguments[0];
                        string setMethod = Inline(elemType) ? nameof(InlineSetPlan) : nameof(SetPlan);
                        plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(setMethod, BindingFlags.Static | BindingFlags.NonPublic)
                            .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                }
                else
                {
                    FieldInfo[] members;
                    if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Tuple<,>) || t.GetGenericTypeDefinition() == typeof(ValueTuple<,>)))
                        members = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    else members = fields(t);
                    if (members == null || t.IsAbstract || t.IsInterface || t.IsPointer || t.IsByRef)
                        throw new NotSupportedException("Unknown snapshot record: " + t.FullName);
                    var identities = new HashSet<(Module, int, Type)>(members.Select(f => (f.Module, f.MetadataToken, f.DeclaringType)));
                    var toClear = new List<FieldInfo>();
                    for (Type cursor = t; cursor != null; cursor = cursor.BaseType)
                        foreach (var field in cursor.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                            if (!identities.Contains((field.Module, field.MetadataToken, field.DeclaringType)))
                                toClear.Add(field);
                    var refFields = new List<FieldInfo>();
                    var inlineFields = new List<FieldInfo>();
                    foreach (var field in members)
                    {
                        if (field.IsStatic) throw new NotSupportedException("Static snapshot field");
                        if (Inline(field.FieldType)) inlineFields.Add(field);
                        else refFields.Add(field);
                    }
                    var defaultCtor = !t.IsValueType ? t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) : null;
                    bool safeTrivialCtor = toClear.Count == 0 && IsSafeTrivialDefaultCtor(defaultCtor);

                    if (toClear.Count == 0 && refFields.Count == 0)
                    {
                        if (!t.IsValueType) pureLeaves.Add(t);
                        if (safeTrivialCtor && !t.IsValueType && inlineFields.Count <= 16)
                        {
                            var typedMethod = new DynamicMethod("SaveSnapshotLeaf_" + t.Name, t, new[] { t }, typeof(SaveSnapshotSchema), true);
                            var lil = typedMethod.GetILGenerator();
                            var dst = lil.DeclareLocal(t);
                            lil.Emit(OpCodes.Newobj, defaultCtor);
                            lil.Emit(OpCodes.Stloc, dst);
                            foreach (var f in inlineFields)
                            {
                                lil.Emit(OpCodes.Ldloc, dst);
                                lil.Emit(OpCodes.Ldarg_0);
                                lil.Emit(OpCodes.Ldfld, f);
                                lil.Emit(OpCodes.Stfld, f);
                            }
                            lil.Emit(OpCodes.Ldloc, dst);
                            lil.Emit(OpCodes.Ret);
                            typedLeafCloners[t] = typedMethod.CreateDelegate(typeof(Func<,>).MakeGenericType(t, t));

                            var objMethod = new DynamicMethod("SaveSnapshotLeafObj_" + t.Name, typeof(object), new[] { typeof(object) }, typeof(SaveSnapshotSchema), true);
                            var oil = objMethod.GetILGenerator();
                            var osrc = oil.DeclareLocal(t);
                            var odst = oil.DeclareLocal(t);
                            oil.Emit(OpCodes.Ldarg_0);
                            oil.Emit(OpCodes.Castclass, t);
                            oil.Emit(OpCodes.Stloc, osrc);
                            oil.Emit(OpCodes.Newobj, defaultCtor);
                            oil.Emit(OpCodes.Stloc, odst);
                            foreach (var f in inlineFields)
                            {
                                oil.Emit(OpCodes.Ldloc, odst);
                                oil.Emit(OpCodes.Ldloc, osrc);
                                oil.Emit(OpCodes.Ldfld, f);
                                oil.Emit(OpCodes.Stfld, f);
                            }
                            oil.Emit(OpCodes.Ldloc, odst);
                            oil.Emit(OpCodes.Ret);
                            var objLeaf = (Func<object, object>)objMethod.CreateDelegate(typeof(Func<object, object>));
                            objLeafCloners[t] = objLeaf;
                            plan = (copy, source) => {
                                var destination = objLeaf(source);
                                copy.Remember(source, destination);
                                return destination;
                            };
                        }
                        else
                        {
                            plan = (copy, source) => {
                                var destination = shallowCopy(source);
                                copy.Remember(source, destination);
                                return destination;
                            };
                        }
                    }
                    else if (!t.IsValueType)
                    {
                        // Single-pass verified-trivial newobj (or MemberwiseClone + Initobj) + Remember(source, dst) + typed ref-field copies.
                        // Always registers identity before visiting children.
                        var cloner = new DynamicMethod("SaveSnapshotRef_" + t.Name, typeof(object), new[] { typeof(SaveSnapshotCopy), typeof(object) }, typeof(SaveSnapshotSchema), true);
                        var il = cloner.GetILGenerator();
                        var src = il.DeclareLocal(t);
                        var dst = il.DeclareLocal(t);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Castclass, t);
                        il.Emit(OpCodes.Stloc, src);
                        if (safeTrivialCtor && inlineFields.Count <= 24)
                        {
                            il.Emit(OpCodes.Newobj, defaultCtor);
                            il.Emit(OpCodes.Stloc, dst);
                            foreach (var f in inlineFields)
                            {
                                il.Emit(OpCodes.Ldloc, dst);
                                il.Emit(OpCodes.Ldloc, src);
                                il.Emit(OpCodes.Ldfld, f);
                                il.Emit(OpCodes.Stfld, f);
                            }
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldloc, src);
                            il.Emit(OpCodes.Call, memberwiseClone);
                            il.Emit(OpCodes.Castclass, t);
                            il.Emit(OpCodes.Stloc, dst);
                            foreach (var field in toClear)
                            {
                                il.Emit(OpCodes.Ldloc, dst);
                                il.Emit(OpCodes.Ldflda, field);
                                il.Emit(OpCodes.Initobj, field.FieldType);
                            }
                        }
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldloc, src);
                        il.Emit(OpCodes.Ldloc, dst);
                        il.Emit(OpCodes.Call, typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.Remember), BindingFlags.Instance | BindingFlags.NonPublic));
                        var copyMethod = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.Copy));
                        var beginSection = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.BeginSection));
                        var endSection = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.EndSection));
                        foreach (var field in refFields)
                        {
                            if (t == traceRoot) { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, field.Name); il.Emit(OpCodes.Call, beginSection); }
                            il.Emit(OpCodes.Ldloc, dst);
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldloc, src);
                            il.Emit(OpCodes.Ldfld, field);
                            if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                            EmitRefFieldCopy(il, field.FieldType, copyMethod);
                            il.Emit(OpCodes.Stfld, field);
                            if (t == traceRoot) { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, endSection); }
                        }
                        il.Emit(OpCodes.Ldloc, dst);
                        il.Emit(OpCodes.Ret);
                        plan = (Func<SaveSnapshotCopy, object, object>)cloner.CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                    else
                    {
                        var method = new DynamicMethod("SaveSnapshotValueFields", typeof(void), new[] { typeof(SaveSnapshotCopy), typeof(object), typeof(object) }, typeof(SaveSnapshotSchema), true);
                        var il = method.GetILGenerator();
                        foreach (var field in toClear)
                        {
                            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Unbox, t);
                            il.Emit(OpCodes.Ldflda, field); il.Emit(OpCodes.Initobj, field.FieldType);
                        }
                        var copyMethod = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.Copy));
                        foreach (var field in refFields)
                        {
                            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Unbox, t);
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Unbox, t);
                            il.Emit(OpCodes.Ldfld, field);
                            if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                            il.Emit(OpCodes.Call, copyMethod);
                            il.Emit(OpCodes.Unbox_Any, field.FieldType);
                            il.Emit(OpCodes.Stfld, field);
                        }
                        il.Emit(OpCodes.Ret);
                        var fill = (Action<SaveSnapshotCopy, object, object>)method.CreateDelegate(typeof(Action<SaveSnapshotCopy, object, object>));
                        plan = (copy, source) => {
                            var destination = shallowCopy(source);
                            copy.Remember(source, destination);
                            fill(copy, source, destination);
                            return destination;
                        };
                    }
                }
                plans.Add(t, plan);
                return plan;
            }
            finally
            {
                planning.Remove(t);
            }
        }

        private void EmitRefFieldCopy(ILGenerator il, Type fieldType, MethodInfo copyMethod)
        {
            if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(List<>))
            {
                var elemType = fieldType.GenericTypeArguments[0];
                if (Inline(elemType))
                {
                    observed.Add(fieldType);
                    il.Emit(OpCodes.Call, typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.CopyInlineListField), BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(elemType));
                    return;
                }
                if (!elemType.IsAbstract && !elemType.IsInterface && !elemType.IsValueType && UsesFieldPlan(elemType) && IsPureLeaf(elemType))
                {
                    observed.Add(fieldType);
                    il.Emit(OpCodes.Call, typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.CopyPureLeafListField), BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(elemType));
                    return;
                }
            }
            else if (fieldType.IsArray && fieldType.GetArrayRank() == 1 && fieldType == fieldType.GetElementType().MakeArrayType())
            {
                var elemType = fieldType.GetElementType();
                if (!elemType.IsAbstract && !elemType.IsInterface && !elemType.IsValueType && UsesFieldPlan(elemType) && IsPureLeaf(elemType))
                {
                    observed.Add(fieldType);
                    il.Emit(OpCodes.Call, typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.CopyPureLeafArrayField), BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(elemType));
                    return;
                }
            }
            il.Emit(OpCodes.Call, copyMethod);
            il.Emit(OpCodes.Unbox_Any, fieldType);
        }

        public void Prepare(Type type)
        {
            if (Atomic(type)) { observed.Add(type); return; }
            if (plans.ContainsKey(type) || type.IsAbstract || type.IsInterface || typeof(Delegate).IsAssignableFrom(type)) return;
            if (Nullable.GetUnderlyingType(type) is Type underlying) { Prepare(underlying); return; }
            Plan(type);
            if (type.IsArray) Prepare(type.GetElementType());
            else if (IsContainer(type) || type.IsGenericType && type.Assembly == typeof(Tuple<,>).Assembly)
                foreach (var arg in type.GenericTypeArguments) Prepare(arg);
            else foreach (var field in fields(type)) Prepare(field.FieldType);
        }

        private static bool IsContainer(Type t) => t.IsGenericType && new[] { typeof(List<>), typeof(Dictionary<,>), typeof(Queue<>), typeof(Stack<>), typeof(HashSet<>) }.Contains(t.GetGenericTypeDefinition());
        private static void RefuseSpecialRecord(Type t)
        {
            if (IsContainer(t) || t.IsArray) return;
            if (typeof(Delegate).IsAssignableFrom(t) || typeof(ISerializable).IsAssignableFrom(t) ||
                typeof(System.Collections.IEnumerable).IsAssignableFrom(t))
                throw new NotSupportedException("Snapshot refuses callbacks/custom serialization/collection records: " + t.FullName);
        }

        private static object InlineArrayPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (T[])value; c.Elements(a.Length);
            // Distinct empty arrays must retain distinct reference identities for Odin ReferenceNode parity.
            var b = a.Length == 0 ? new T[0] : (T[])a.Clone();
            c.Remember(a, b);
            return b;
        }
        private static object PureLeafArrayPlan<T>(SaveSnapshotCopy c, object value) where T : class
        {
            var a = (T[])value; int n = a.Length; c.Elements(n);
            if (n == 0) { var empty = new T[0]; c.Remember(a, empty); return empty; }
            var b = new T[n]; c.Remember(a, b);
            var expected = typeof(T);
            var typedCloner = c.GetTypedLeafCloner<T>();
            if (typedCloner != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) continue;
                    b[i] = x.GetType() == expected ? c.CopyPureLeafTyped(x, typedCloner) : (T)c.Copy(x);
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) continue;
                    b[i] = x.GetType() == expected ? (T)c.CopyPureLeaf(x, shallowCopy) : (T)c.Copy(x);
                }
            }
            return b;
        }
        private static object RefArrayPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (T[])value; c.Elements(a.Length);
            if (a.Length == 0) { var empty = new T[0]; c.Remember(a, empty); return empty; }
            var b = new T[a.Length]; c.Remember(a, b);
            for (int i = 0; i < a.Length; i++) b[i] = (T)c.Copy(a[i]);
            return b;
        }
        private static object InlineListPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (List<T>)value; int n = a.Count; c.Elements(n);
            var b = n == 0 ? new List<T>() : new List<T>(a);
            c.Remember(a, b);
            return b;
        }
        private static object PureLeafListPlan<T>(SaveSnapshotCopy c, object value) where T : class
        {
            var a = (List<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new List<T>(); c.Remember(a, empty); return empty; }
            var b = new List<T>(n); c.Remember(a, b);
            var expected = typeof(T);
            var typedCloner = c.GetTypedLeafCloner<T>();
            if (typedCloner != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) { b.Add(null); continue; }
                    b.Add(x.GetType() == expected ? c.CopyPureLeafTyped(x, typedCloner) : (T)c.Copy(x));
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) { b.Add(null); continue; }
                    b.Add(x.GetType() == expected ? (T)c.CopyPureLeaf(x, shallowCopy) : (T)c.Copy(x));
                }
            }
            return b;
        }
        private static object ListPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (List<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new List<T>(); c.Remember(a, empty); return empty; }
            var b = new List<T>(n); c.Remember(a, b);
            var expected = typeof(T);
            var expectedEntry = !expected.IsAbstract && !expected.IsInterface && !expected.IsValueType ? c.EntryFor(expected) : null;
            if (expectedEntry != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) b.Add(default);
                    else if (x.GetType() == expected) b.Add((T)c.CopyKnown(x, expectedEntry));
                    else b.Add((T)c.Copy(x));
                }
            }
            else
            {
                for (int i = 0; i < n; i++) b.Add((T)c.Copy(a[i]));
            }
            return b;
        }

        internal void CheckComparer<T>(IEqualityComparer<T> comparer)
        {
            // Never cache stateful StringComparer instances by Type (Ordinal and OrdinalIgnoreCase share a type on Mono).
            if (ReferenceEquals(comparer, EqualityComparer<T>.Default) || ReferenceEquals(comparer, StringComparer.Ordinal) || ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase))
            {
                observed.Add(comparer.GetType());
                return;
            }
            var type = comparer.GetType();
            if (verifiedComparers.Contains(type)) return;
            // Odin can deserialize a fresh instance of a framework comparer. These exact
            // stateless framework types are safe even when they are not the singleton.
            bool standard = type.Assembly == typeof(EqualityComparer<>).Assembly && type.IsGenericType && type.GenericTypeArguments.SequenceEqual(new[] { typeof(T) }) &&
                new[] { "System.Collections.Generic.GenericEqualityComparer`1", "System.Collections.Generic.ObjectEqualityComparer`1", "System.Collections.Generic.EnumEqualityComparer`1", "System.Collections.Generic.NullableEqualityComparer`1" }.Contains(type.GetGenericTypeDefinition().FullName);
            if (standard) for (Type t = type; t != null; t = t.BaseType)
                if (t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Length != 0) standard = false;
            if (!standard)
                throw new NotSupportedException("Custom snapshot collection comparer: " + type.FullName);
            verifiedComparers.Add(type);
            observed.Add(type);
        }

        private static object InlineInlineDictionaryPlan<K, V>(SaveSnapshotCopy c, object value)
        {
            var a = (Dictionary<K, V>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Dictionary<K, V>(a.Comparer); c.Remember(a, empty); return empty; }
            var b = new Dictionary<K, V>(n, a.Comparer); c.Remember(a, b);
            foreach (var x in a) b.Add(x.Key, x.Value);
            return b;
        }
        private static object InlineRefDictionaryPlan<K, V>(SaveSnapshotCopy c, object value)
        {
            var a = (Dictionary<K, V>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Dictionary<K, V>(a.Comparer); c.Remember(a, empty); return empty; }
            var b = new Dictionary<K, V>(n, a.Comparer); c.Remember(a, b);
            var expected = typeof(V);
            var expectedEntry = !expected.IsAbstract && !expected.IsInterface && !expected.IsValueType ? c.EntryFor(expected) : null;
            if (expectedEntry != null)
            {
                foreach (var x in a)
                {
                    var v = x.Value;
                    if (v == null) b.Add(x.Key, default);
                    else if (v.GetType() == expected) b.Add(x.Key, (V)c.CopyKnown(v, expectedEntry));
                    else b.Add(x.Key, (V)c.Copy(v));
                }
            }
            else
            {
                foreach (var x in a) b.Add(x.Key, (V)c.Copy(x.Value));
            }
            return b;
        }
        private static object RefInlineDictionaryPlan<K, V>(SaveSnapshotCopy c, object value)
        {
            var a = (Dictionary<K, V>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Dictionary<K, V>(a.Comparer); c.Remember(a, empty); return empty; }
            var b = new Dictionary<K, V>(n, a.Comparer); c.Remember(a, b);
            foreach (var x in a) b.Add((K)c.Copy(x.Key), x.Value);
            return b;
        }
        private static object DictionaryPlan<K, V>(SaveSnapshotCopy c, object value)
        {
            var a = (Dictionary<K, V>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Dictionary<K, V>(a.Comparer); c.Remember(a, empty); return empty; }
            var b = new Dictionary<K, V>(n, a.Comparer); c.Remember(a, b);
            foreach (var x in a) b.Add((K)c.Copy(x.Key), (V)c.Copy(x.Value));
            return b;
        }
        private static object InlineSetPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (HashSet<T>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            var b = n == 0 ? new HashSet<T>(a.Comparer) : new HashSet<T>(a, a.Comparer);
            c.Remember(a, b);
            return b;
        }
        private static object SetPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (HashSet<T>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            var b = new HashSet<T>(a.Comparer); c.Remember(a, b);
            if (n == 0) return b;
            foreach (var x in a) b.Add((T)c.Copy(x));
            return b;
        }
        private static object InlineQueuePlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (Queue<T>)value; int n = a.Count; c.Elements(n);
            var b = n == 0 ? new Queue<T>() : new Queue<T>(a);
            c.Remember(a, b);
            return b;
        }
        private static object QueuePlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (Queue<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Queue<T>(); c.Remember(a, empty); return empty; }
            var b = new Queue<T>(n); c.Remember(a, b);
            foreach (var x in a) b.Enqueue((T)c.Copy(x));
            return b;
        }
        private static object InlineStackPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (Stack<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Stack<T>(); c.Remember(a, empty); return empty; }
            var b = new Stack<T>(n); c.Remember(a, b);
            var items = a.ToArray();
            for (int i = items.Length - 1; i >= 0; i--) b.Push(items[i]);
            return b;
        }
        private static object StackPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (Stack<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Stack<T>(); c.Remember(a, empty); return empty; }
            var b = new Stack<T>(n); c.Remember(a, b);
            var items = a.ToArray();
            for (int i = items.Length - 1; i >= 0; i--) b.Push((T)c.Copy(items[i]));
            return b;
        }
    }

    public sealed class SaveSnapshotCopy
    {
        private struct RefEntry
        {
            public object Key;
            public object Value;
            public int Next;
        }

        private sealed class Identity : IEqualityComparer<object>
        {
            public static readonly Identity Instance = new Identity();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }

        private sealed class CaptureScope
        {
            public int Id;
            public object Root;
            public object Clone;
            public int StartObjects;
            public long StartElements;
            public int SubtreeObjects;
            public long SubtreeElements;
            public bool Disqualified;
        }

        private readonly SaveSnapshotSchema schema;
        private readonly SaveSnapshotCache cache;
        private int[] refBuckets;
        private RefEntry[] refEntries;
        private int refCount;
        private int refBucketShift;
        private readonly Dictionary<object, int> ownerScope;
        private readonly List<CaptureScope> scopes;
        private readonly long deadline;
        private int depth, visits, activeScopeId;
        private Type lastType;
        private SaveSnapshotSchema.TypeEntry lastEntry;
        private string section; private long sectionStart; private int sectionObjects;
        public readonly List<(string Name, double Milliseconds, int Objects)> Sections = new List<(string, double, int)>();
        public int Objects { get; private set; }
        public long ElementCount { get; private set; }
        public int CacheHits { get; private set; }
        internal int TrackedAliasCount => refCount;

        public SaveSnapshotCopy(SaveSnapshotSchema schema, double maximumMilliseconds = 250)
            : this(schema, maximumMilliseconds, null, 0) { }

        public SaveSnapshotCopy(SaveSnapshotSchema schema, double maximumMilliseconds, SaveSnapshotCache cache, int initialCapacity = 0)
        {
            this.schema = schema;
            this.cache = cache;
            int hint = initialCapacity > 0 ? initialCapacity : schema.LastRefCount;
            int size = 64;
            int shift = 26; // 32 - log2(64)
            if (hint > 0)
            {
                long target = Math.Min((long)hint + 64, 4194304);
                while (size < target) { size <<= 1; shift--; }
            }
            var pooled = System.Threading.Interlocked.Exchange(ref schema.PooledRefBuffers, null);
            if (pooled != null && pooled.Buckets != null && pooled.Entries is RefEntry[] pooledEntries && pooled.Buckets.Length >= size && pooledEntries.Length == pooled.Buckets.Length)
            {
                refBuckets = pooled.Buckets;
                refEntries = pooledEntries;
                int s = refBuckets.Length;
                int sh = 32;
                while (s > 1) { s >>= 1; sh--; }
                refBucketShift = sh;
            }
            else
            {
                refBuckets = new int[size];
                refEntries = new RefEntry[size];
                refBucketShift = shift;
            }
            if (cache != null)
            {
                int scopeCap = initialCapacity > 0 ? Math.Min(Math.Max(initialCapacity, 256), 262144) : 256;
                ownerScope = new Dictionary<object, int>(scopeCap, Identity.Instance);
                scopes = new List<CaptureScope>(64);
            }
            deadline = Stopwatch.GetTimestamp() + (long)(maximumMilliseconds * Stopwatch.Frequency / 1000);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int BucketFor(object key) =>
            (int)(((uint)RuntimeHelpers.GetHashCode(key) * 2654435761u) >> refBucketShift);

        private void GrowRefTable()
        {
            int newSize = refEntries.Length << 1;
            int newShift = refBucketShift - 1;
            var nextBuckets = new int[newSize];
            var nextEntries = new RefEntry[newSize];
            Array.Copy(refEntries, nextEntries, refCount);
            for (int i = 0; i < refCount; i++)
            {
                int b = (int)(((uint)RuntimeHelpers.GetHashCode(nextEntries[i].Key) * 2654435761u) >> newShift);
                nextEntries[i].Next = nextBuckets[b];
                nextBuckets[b] = i + 1;
            }
            refBuckets = nextBuckets;
            refEntries = nextEntries;
            refBucketShift = newShift;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetCopy(object source, out object existing)
        {
            int idx = refBuckets[BucketFor(source)];
            var entries = refEntries;
            while (idx != 0)
            {
                int slot = idx - 1;
                if (ReferenceEquals(entries[slot].Key, source)) { existing = entries[slot].Value; return true; }
                idx = entries[slot].Next;
            }
            existing = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddCopy(object source, object destination)
        {
            if (refCount == refEntries.Length) GrowRefTable();
            int b = BucketFor(source);
            int slot = refCount++;
            refEntries[slot].Key = source;
            refEntries[slot].Value = destination;
            refEntries[slot].Next = refBuckets[b];
            refBuckets[b] = slot + 1;
        }

        public object Copy(object source)
        {
            if (source == null) return null;
            var type = source.GetType();
            var entry = GetEntry(type);
            if (entry.IsAtomic) return source;
            return CopyKnown(source, entry);
        }

        internal SaveSnapshotSchema.TypeEntry EntryFor(Type type) => schema.EntryFor(type);

        internal object CopyKnown(object source, SaveSnapshotSchema.TypeEntry entry)
        {
            if (entry.IsPureLeaf && ownerScope == null)
                return CopyPureLeafFast(source, entry.LeafCloner);

            if (TryGetCopy(source, out var existing))
            {
                // Cross-scope alias detected: neither scope is an isolated subgraph.
                if (ownerScope != null)
                {
                    if (ownerScope.TryGetValue(source, out int sourceOwner))
                    {
                        if (sourceOwner != activeScopeId)
                        {
                            if (sourceOwner > 0) scopes[sourceOwner - 1].Disqualified = true;
                            if (activeScopeId > 0) scopes[activeScopeId - 1].Disqualified = true;
                        }
                    }
                    else if (activeScopeId > 0)
                    {
                        // Referenced an object created outside any scope before this scope began.
                        scopes[activeScopeId - 1].Disqualified = true;
                    }
                }
                return existing;
            }
            if (entry.IsInline)
            {
                // A value behind object/interface is a mutable box. Detach it while
                // retaining aliases to the same box within this snapshot.
                var clone = SaveSnapshotSchema.CloneBox(source); Remember(source, clone); return clone;
            }

            // Subtree cache lookup (only at top-level outside nested scopes to guarantee clean isolation).
            if (cache != null && activeScopeId == 0 && cache.IsEligible(source))
            {
                if (cache.TryGet(source, out var cached))
                {
                    AddCopy(source, cached.Clone);
                    Objects += cached.SubtreeObjects;
                    ElementCount += cached.SubtreeElements;
                    CacheHits++;
                    return cached.Clone;
                }
                return CopyNewScope(source, entry);
            }

            if (entry.IsPureLeaf)
            {
                if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                    throw new NotSupportedException("Snapshot capture budget exceeded");
                var leaf = entry.LeafCloner(source);
                Remember(source, leaf);
                return leaf;
            }

            if (++depth > 128) { depth--; throw new NotSupportedException("Snapshot graph depth exceeds 128"); }
            try
            {
                if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                    throw new NotSupportedException("Snapshot capture budget exceeded");
                var result = entry.Plan(this, source);
                if (depth == 1 && refCount > schema.LastRefCount) schema.LastRefCount = Math.Min(refCount, 2097152);
                return result;
            }
            finally { depth--; }
        }

        // Clears all object references from the tracking map and returns its backing arrays to the schema's
        // single-slot scratch pool so subsequent captures avoid LOH allocations and Gen2 GC pauses.
        public void ReleaseBuffers()
        {
            if (refBuckets == null || refEntries == null) return;
            var buckets = refBuckets;
            var entries = refEntries;
            int used = refCount;
            refBuckets = null;
            refEntries = null;
            refCount = 0;
            if (entries.Length <= 2097152)
            {
                Array.Clear(entries, 0, used);
                Array.Clear(buckets, 0, buckets.Length);
                System.Threading.Interlocked.Exchange(ref schema.PooledRefBuffers, new SaveSnapshotSchema.RefBufferPool { Buckets = buckets, Entries = entries });
            }
        }

        internal List<T> CopyInlineListField<T>(List<T> source)
        {
            if (source == null) return null;
            if (ownerScope != null || source.GetType() != typeof(List<T>)) return (List<T>)Copy(source);
            if (TryGetCopy(source, out var existing)) return (List<T>)existing;
            int n = source.Count;
            Elements(n);
            var b = n == 0 ? new List<T>() : new List<T>(source);
            Remember(source, b);
            return b;
        }

        internal List<T> CopyPureLeafListField<T>(List<T> source) where T : class
        {
            if (source == null) return null;
            if (ownerScope != null || source.GetType() != typeof(List<T>)) return (List<T>)Copy(source);
            if (TryGetCopy(source, out var existing)) return (List<T>)existing;
            int n = source.Count;
            Elements(n);
            if (n == 0) { var empty = new List<T>(); Remember(source, empty); return empty; }
            var b = new List<T>(n);
            Remember(source, b);
            var expected = typeof(T);
            var typedCloner = schema.GetTypedLeafCloner<T>();
            if (typedCloner != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = source[i];
                    if (x == null) { b.Add(null); continue; }
                    b.Add(x.GetType() == expected ? CopyPureLeafTyped(x, typedCloner) : (T)Copy(x));
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    var x = source[i];
                    if (x == null) { b.Add(null); continue; }
                    b.Add(x.GetType() == expected ? (T)CopyPureLeafFast(x, SaveSnapshotSchema.CloneBox) : (T)Copy(x));
                }
            }
            return b;
        }

        internal T[] CopyPureLeafArrayField<T>(T[] source) where T : class
        {
            if (source == null) return null;
            if (ownerScope != null || source.GetType() != typeof(T[])) return (T[])Copy(source);
            if (TryGetCopy(source, out var existing)) return (T[])existing;
            int n = source.Length;
            Elements(n);
            if (n == 0) { var empty = new T[0]; Remember(source, empty); return empty; }
            var b = new T[n];
            Remember(source, b);
            var expected = typeof(T);
            var typedCloner = schema.GetTypedLeafCloner<T>();
            if (typedCloner != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = source[i];
                    if (x == null) continue;
                    b[i] = x.GetType() == expected ? CopyPureLeafTyped(x, typedCloner) : (T)Copy(x);
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    var x = source[i];
                    if (x == null) continue;
                    b[i] = x.GetType() == expected ? (T)CopyPureLeafFast(x, SaveSnapshotSchema.CloneBox) : (T)Copy(x);
                }
            }
            return b;
        }

        // Single-bucket lookup-or-clone for pure leaf reference types (zero child references, so cloner cannot recurse or resize refEntries).
        private object CopyPureLeafFast(object source, Func<object, object> cloner)
        {
            if (refCount == refEntries.Length) GrowRefTable();
            int b = BucketFor(source);
            var entries = refEntries;
            for (int idx = refBuckets[b]; idx != 0; idx = entries[idx - 1].Next)
                if (ReferenceEquals(entries[idx - 1].Key, source)) return entries[idx - 1].Value;
            if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                throw new NotSupportedException("Snapshot capture budget exceeded");
            var clone = cloner(source);
            int slot = refCount++;
            entries[slot].Key = source;
            entries[slot].Value = clone;
            entries[slot].Next = refBuckets[b];
            refBuckets[b] = slot + 1;
            Objects++;
            return clone;
        }

        internal T CopyPureLeafTyped<T>(T source, Func<T, T> cloner) where T : class
        {
            if (ownerScope != null) return (T)CopyPureLeaf(source, x => cloner((T)x));
            if (refCount == refEntries.Length) GrowRefTable();
            int b = BucketFor(source);
            var entries = refEntries;
            for (int idx = refBuckets[b]; idx != 0; idx = entries[idx - 1].Next)
                if (ReferenceEquals(entries[idx - 1].Key, source)) return (T)entries[idx - 1].Value;
            if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                throw new NotSupportedException("Snapshot capture budget exceeded");
            var clone = cloner(source);
            int slot = refCount++;
            entries[slot].Key = source;
            entries[slot].Value = clone;
            entries[slot].Next = refBuckets[b];
            refBuckets[b] = slot + 1;
            Objects++;
            return clone;
        }

        internal Func<T, T> GetTypedLeafCloner<T>() where T : class => schema.GetTypedLeafCloner<T>();

        internal object CopyPureLeaf(object source, Func<object, object> cloner)
        {
            if (ownerScope == null) return CopyPureLeafFast(source, cloner);
            if (TryGetCopy(source, out var existing))
            {
                if (ownerScope.TryGetValue(source, out int sourceOwner))
                {
                    if (sourceOwner != activeScopeId)
                    {
                        if (sourceOwner > 0) scopes[sourceOwner - 1].Disqualified = true;
                        if (activeScopeId > 0) scopes[activeScopeId - 1].Disqualified = true;
                    }
                }
                else if (activeScopeId > 0)
                {
                    scopes[activeScopeId - 1].Disqualified = true;
                }
                return existing;
            }
            if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                throw new NotSupportedException("Snapshot capture budget exceeded");
            var clone = cloner(source);
            Remember(source, clone);
            return clone;
        }

        internal void CheckComparer<T>(IEqualityComparer<T> comparer) => schema.CheckComparer(comparer);

        private object CopyNewScope(object source, SaveSnapshotSchema.TypeEntry entry)
        {
            if (++depth > 128) { depth--; throw new NotSupportedException("Snapshot graph depth exceeds 128"); }
            var scope = new CaptureScope
            {
                Id = scopes.Count + 1,
                Root = source,
                StartObjects = Objects,
                StartElements = ElementCount
            };
            scopes.Add(scope);
            activeScopeId = scope.Id;
            try
            {
                if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                    throw new NotSupportedException("Snapshot capture budget exceeded");
                object clone = entry.Plan(this, source);
                scope.Clone = clone;
                scope.SubtreeObjects = Objects - scope.StartObjects;
                scope.SubtreeElements = ElementCount - scope.StartElements;
                return clone;
            }
            finally
            {
                activeScopeId = 0;
                depth--;
            }
        }

        // Commits only scopes proven to have zero inbound or outbound external reference aliases
        // across the entire completed root Copy().
        public void CommitCache()
        {
            if (cache == null || scopes == null || scopes.Count == 0) return;
            for (int i = 0; i < scopes.Count; i++)
            {
                var s = scopes[i];
                if (s.Clone == null) continue;
                if (s.Disqualified)
                {
                    cache.RecordDisqualified();
                }
                else
                {
                    cache.Store(s.Root, s.Clone, s.SubtreeObjects, s.SubtreeElements);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SaveSnapshotSchema.TypeEntry GetEntry(Type type)
        {
            if (ReferenceEquals(type, lastType)) return lastEntry;
            var entry = schema.EntryFor(type);
            lastType = type;
            lastEntry = entry;
            return entry;
        }

        internal void Remember(object source, object destination)
        {
            Objects++;
            AddCopy(source, destination);
            if (ownerScope != null && activeScopeId > 0) ownerScope[source] = activeScopeId;
        }
        internal bool Inline(Type type) => schema.Inline(type);
        internal void Observe(Type type) => schema.Observe(type);
        public void BeginSection(string name) { section = name; sectionStart = Stopwatch.GetTimestamp(); sectionObjects = Objects; }
        public void EndSection() { Sections.Add((section, (Stopwatch.GetTimestamp() - sectionStart) * 1000.0 / Stopwatch.Frequency, Objects - sectionObjects)); }
        internal void Elements(int count)
        {
            ElementCount += count;
            if (ElementCount > 10000000 || Stopwatch.GetTimestamp() > deadline) throw new NotSupportedException("Snapshot element/time budget exceeded");
        }
    }
}
