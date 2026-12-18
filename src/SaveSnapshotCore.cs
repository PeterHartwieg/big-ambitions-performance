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
    // The caller supplies an audited field policy; unknown records fail before they reach a worker.
    public sealed class SaveSnapshotSchema
    {
        internal sealed class TypeEntry
        {
            public readonly Type Type;
            public readonly bool IsAtomic;
            public readonly bool IsInline;
            public readonly bool IsImmutable;
            public readonly bool IsPureLeaf;
            public readonly bool SkipAliasTracking;
            public Func<SaveSnapshotCopy, object, object> Plan;

            public TypeEntry(Type type, bool isAtomic, bool isInline, bool isImmutable, bool isPureLeaf, bool skipAliasTracking, Func<SaveSnapshotCopy, object, object> plan)
            {
                Type = type; IsAtomic = isAtomic; IsInline = isInline; IsImmutable = isImmutable; IsPureLeaf = isPureLeaf; SkipAliasTracking = skipAliasTracking; Plan = plan;
            }
        }

        private readonly Func<Type, FieldInfo[]> fields;
        private readonly Dictionary<Type, bool> inline = new Dictionary<Type, bool>();
        private readonly HashSet<Type> observed = new HashSet<Type>();
        private readonly HashSet<Type> verifiedComparers = new HashSet<Type>();
        private readonly HashSet<Type> immutableTypes;
        private readonly HashSet<Type> noAliasTypes;
        private readonly Func<FieldInfo, bool> immutableListField;
        private readonly Func<object, bool> immutableElementGuard;
        private readonly Type traceRoot;
        private readonly Dictionary<Type, Func<SaveSnapshotCopy, object, object>> plans = new Dictionary<Type, Func<SaveSnapshotCopy, object, object>>();
        private readonly Dictionary<Type, Delegate> directCloners = new Dictionary<Type, Delegate>();
        private readonly Dictionary<Type, TypeEntry> entries = new Dictionary<Type, TypeEntry>();
        private readonly HashSet<Type> pureLeaves = new HashSet<Type>();
        private static readonly Func<object, object> shallowCopy = CreateShallowCopy();
        public static readonly Assembly DynamicMethodHostAssembly =
            new DynamicMethod("SaveSnapshotHostProbe", typeof(void), Type.EmptyTypes, true).Module.Assembly;
        private static Func<object, object> CreateShallowCopy()
        {
            var method = new DynamicMethod("SaveSnapshotShallowCopy", typeof(object), new[] { typeof(object) }, typeof(SaveSnapshotSchema), true);
            var il = method.GetILGenerator(); il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)); il.Emit(OpCodes.Ret);
            return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
        }
        public SaveSnapshotSchema(Func<Type, FieldInfo[]> fields, Type traceRoot = null)
            : this(fields, traceRoot, null, null, null, null) { }

        public SaveSnapshotSchema(Func<Type, FieldInfo[]> fields, Type traceRoot,
            IEnumerable<Type> immutableTypes, Func<FieldInfo, bool> immutableListField = null, Func<object, bool> immutableElementGuard = null,
            IEnumerable<Type> noAliasTypes = null)
        {
            this.fields = fields;
            this.traceRoot = traceRoot;
            this.immutableTypes = immutableTypes != null ? new HashSet<Type>(immutableTypes) : null;
            this.noAliasTypes = noAliasTypes != null ? new HashSet<Type>(noAliasTypes) : null;
            this.immutableListField = immutableListField;
            this.immutableElementGuard = immutableElementGuard;
        }

        public int PlanCount => plans.Count;
        public int Revision => plans.Count + inline.Count + observed.Count;
        public IEnumerable<Type> PlannedTypes => plans.Keys;
        public IEnumerable<Type> WarmTypes => plans.Keys.Concat(inline.Where(p => p.Key.IsValueType).Select(p => p.Key)).Concat(observed).Distinct();
        internal void Observe(Type type) { observed.Add(type); }
        internal bool IsImmutableType(Type t) => immutableTypes != null && immutableTypes.Contains(t);
        internal bool SkipAlias(Type t) => noAliasTypes != null && noAliasTypes.Contains(t);
        internal bool IsPureLeaf(Type t)
        {
            if (pureLeaves.Contains(t)) return true;
            if (!plans.ContainsKey(t) && UsesFieldPlan(t) && !t.IsAbstract && !t.IsInterface && !t.IsValueType && !t.IsPointer && !t.IsByRef)
                Plan(t);
            return pureLeaves.Contains(t);
        }
        internal bool CheckImmutableElement(object elem) => immutableElementGuard == null || immutableElementGuard(elem);
        internal TypeEntry EntryFor(Type type)
        {
            if (entries.TryGetValue(type, out var entry)) return entry;
            observed.Add(type);
            if (Atomic(type))
            {
                entry = new TypeEntry(type, true, true, false, false, false, null);
                entries[type] = entry;
                return entry;
            }
            if (Inline(type))
            {
                entry = new TypeEntry(type, false, true, false, false, false, null);
                entries[type] = entry;
                return entry;
            }
            var plan = Plan(type);
            entry = new TypeEntry(type, false, false, IsImmutableType(type), pureLeaves.Contains(type), SkipAlias(type), plan);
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
            if (plans.TryGetValue(t, out var plan)) return plan;
            RefuseSpecialRecord(t);
            if (t.IsArray)
            {
                if (t.GetArrayRank() != 1 || t != t.GetElementType().MakeArrayType()) throw new NotSupportedException("Only zero-based vectors are supported");
                var elemType = t.GetElementType();
                bool elemInline = Inline(elemType);
                string arrayMethod = elemInline ? nameof(InlineArrayPlan) : nameof(RefArrayPlan);
                plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(arrayMethod, BindingFlags.Static | BindingFlags.NonPublic)
                    .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
            }
            else if (IsContainer(t))
            {
                var d = t.GetGenericTypeDefinition();
                if (d == typeof(List<>))
                {
                    var elemType = t.GenericTypeArguments[0];
                    bool skipListAlias = SkipAlias(t);
                    string listMethod;
                    if (Inline(elemType)) listMethod = skipListAlias ? nameof(NoAliasInlineListPlan) : nameof(InlineListPlan);
                    else if (IsImmutableType(elemType)) listMethod = nameof(ImmutableListPlan);
                    else if (!elemType.IsAbstract && !elemType.IsInterface && !elemType.IsValueType && UsesFieldPlan(elemType) && IsPureLeaf(elemType))
                        listMethod = skipListAlias && SkipAlias(elemType) ? nameof(NoAliasPureLeafListPlan) : nameof(PureLeafListPlan);
                    else listMethod = skipListAlias ? nameof(NoAliasListPlan) : nameof(ListPlan);
                    plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(listMethod, BindingFlags.Static | BindingFlags.NonPublic)
                        .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                }
                else if (d == typeof(Queue<>))
                {
                    var elemType = t.GenericTypeArguments[0];
                    string qMethod = Inline(elemType) ? nameof(InlineQueuePlan) : IsImmutableType(elemType) ? nameof(ImmutableQueuePlan) : nameof(QueuePlan);
                    plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(qMethod, BindingFlags.Static | BindingFlags.NonPublic)
                        .MakeGenericMethod(elemType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                }
                else if (d == typeof(Dictionary<,>))
                {
                    var keyType = t.GenericTypeArguments[0];
                    var valType = t.GenericTypeArguments[1];
                    if (Inline(keyType) && !valType.IsAbstract && !valType.IsInterface && !valType.IsValueType && UsesFieldPlan(valType) && SkipAlias(valType))
                    {
                        Plan(valType);
                        if (directCloners.TryGetValue(valType, out var valCloner) && valCloner is Delegate)
                        {
                            plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(nameof(DirectValueDictionaryPlan), BindingFlags.Static | BindingFlags.NonPublic)
                                .MakeGenericMethod(keyType, valType).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                        }
                    }
                    if (plan == null)
                    {
                        plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(nameof(DictionaryPlan), BindingFlags.Static | BindingFlags.NonPublic)
                            .MakeGenericMethod(t.GenericTypeArguments).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                    }
                }
                else
                {
                    string method = d == typeof(Stack<>) ? nameof(StackPlan) : nameof(SetPlan);
                    plan = (Func<SaveSnapshotCopy, object, object>)typeof(SaveSnapshotSchema).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)
                        .MakeGenericMethod(t.GenericTypeArguments).CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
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
                foreach (var field in members)
                {
                    if (field.IsStatic) throw new NotSupportedException("Static snapshot field");
                    if (!Inline(field.FieldType)) refFields.Add(field);
                }
                bool skipSelfAlias = SkipAlias(t);
                var defaultCtor = !t.IsValueType ? t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) : null;
                bool trivialCtor = IsTrivialDefaultCtor(defaultCtor);
                var inlineFields = new List<FieldInfo>();
                foreach (var field in members)
                    if (Inline(field.FieldType)) inlineFields.Add(field);

                if (toClear.Count == 0 && refFields.Count == 0)
                {
                    if (!t.IsValueType) pureLeaves.Add(t);
                    if (trivialCtor && !t.IsValueType && inlineFields.Count <= 16)
                    {
                        var leafMethod = new DynamicMethod("SaveSnapshotLeaf_" + t.Name, t, new[] { t }, typeof(SaveSnapshotSchema), true);
                        var lil = leafMethod.GetILGenerator();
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
                        var typedLeaf = leafMethod.CreateDelegate(typeof(Func<,>).MakeGenericType(t, t));
                        directCloners[t] = typedLeaf;
                        var objLeafMethod = new DynamicMethod("SaveSnapshotLeafObj_" + t.Name, typeof(object), new[] { typeof(object) }, typeof(SaveSnapshotSchema), true);
                        var oil = objLeafMethod.GetILGenerator();
                        var odst = oil.DeclareLocal(t);
                        var osrc = oil.DeclareLocal(t);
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
                        var objLeaf = (Func<object, object>)objLeafMethod.CreateDelegate(typeof(Func<object, object>));
                        if (skipSelfAlias)
                        {
                            plan = (copy, source) => { copy.CountObjectOnly(); return objLeaf(source); };
                        }
                        else
                        {
                            plan = (copy, source) => { var destination = objLeaf(source); copy.Remember(source, destination); return destination; };
                        }
                    }
                    else if (skipSelfAlias)
                    {
                        plan = (copy, source) => {
                            var destination = shallowCopy(source);
                            copy.CountObjectOnly();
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
                else if (skipSelfAlias && !t.IsValueType && t != traceRoot)
                {
                    // Single-pass merged cloner: trivial newobj (when zero field initializers/toClear) or
                    // MemberwiseClone + Initobj(toClear) + typed ref field copies in ONE DynamicMethod!
                    var cloner = new DynamicMethod("SaveSnapshotDirect_" + t.Name, t, new[] { typeof(SaveSnapshotCopy), t }, typeof(SaveSnapshotSchema), true);
                    var il = cloner.GetILGenerator();
                    var dst = il.DeclareLocal(t);
                    if (trivialCtor && toClear.Count == 0)
                    {
                        il.Emit(OpCodes.Newobj, defaultCtor);
                        il.Emit(OpCodes.Stloc, dst);
                        foreach (var f in inlineFields)
                        {
                            il.Emit(OpCodes.Ldloc, dst);
                            il.Emit(OpCodes.Ldarg_1);
                            il.Emit(OpCodes.Ldfld, f);
                            il.Emit(OpCodes.Stfld, f);
                        }
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Call, typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic));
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
                    il.Emit(OpCodes.Call, typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.CountObjectOnly), BindingFlags.Instance | BindingFlags.NonPublic));
                    var copyMethod = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.Copy));
                    foreach (var field in refFields)
                    {
                        il.Emit(OpCodes.Ldloc, dst);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldfld, field);
                        if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                        EmitFieldCopyCall(il, field, copyMethod);
                        il.Emit(OpCodes.Stfld, field);
                    }
                    il.Emit(OpCodes.Ldloc, dst);
                    il.Emit(OpCodes.Ret);
                    var typedDirect = cloner.CreateDelegate(typeof(Func<,,>).MakeGenericType(typeof(SaveSnapshotCopy), t, t));
                    directCloners[t] = typedDirect;

                    var objCloner = new DynamicMethod("SaveSnapshotDirectObj_" + t.Name, typeof(object), new[] { typeof(SaveSnapshotCopy), typeof(object) }, typeof(SaveSnapshotSchema), true);
                    var oil = objCloner.GetILGenerator();
                    oil.Emit(OpCodes.Ldarg_0);
                    oil.Emit(OpCodes.Ldarg_1);
                    oil.Emit(OpCodes.Castclass, t);
                    oil.Emit(OpCodes.Call, cloner);
                    oil.Emit(OpCodes.Ret);
                    plan = (Func<SaveSnapshotCopy, object, object>)objCloner.CreateDelegate(typeof(Func<SaveSnapshotCopy, object, object>));
                }
                else
                {
                    var method = new DynamicMethod("SaveSnapshotFields", typeof(void), new[] { typeof(SaveSnapshotCopy), typeof(object), typeof(object) }, typeof(SaveSnapshotSchema), true);
                    var il = method.GetILGenerator();
                    // Copy inline values with the runtime's bulk field copy, then clear every
                    // non-save field before detaching references. Runtime Unity caches never survive.
                    foreach (var field in toClear)
                    {
                        il.Emit(OpCodes.Ldarg_2); il.Emit(t.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, t);
                        il.Emit(OpCodes.Ldflda, field); il.Emit(OpCodes.Initobj, field.FieldType);
                    }
                    var copyMethod = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.Copy));
                    var beginSection = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.BeginSection));
                    var endSection = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.EndSection));
                    foreach (var field in refFields)
                    {
                        if (t == traceRoot) { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, field.Name); il.Emit(OpCodes.Callvirt, beginSection); }
                        il.Emit(OpCodes.Ldarg_2); il.Emit(t.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, t);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1); il.Emit(t.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, t);
                        il.Emit(OpCodes.Ldfld, field);
                        if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                        EmitFieldCopyCall(il, field, copyMethod);
                        il.Emit(OpCodes.Stfld, field);
                        if (t == traceRoot) { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Callvirt, endSection); }
                    }
                    il.Emit(OpCodes.Ret);
                    var fill = (Action<SaveSnapshotCopy, object, object>)method.CreateDelegate(typeof(Action<SaveSnapshotCopy, object, object>));
                    if (skipSelfAlias)
                    {
                        plan = (copy, source) => {
                            var destination = shallowCopy(source);
                            copy.CountObjectOnly();
                            fill(copy, source, destination);
                            return destination;
                        };
                    }
                    else
                    {
                        plan = (copy, source) => {
                            var destination = shallowCopy(source);
                            copy.Remember(source, destination);
                            fill(copy, source, destination);
                            return destination;
                        };
                    }
                }
            }
            plans.Add(t, plan); return plan;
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
        private static bool IsTrivialDefaultCtor(ConstructorInfo ctor)
        {
            if (ctor == null || ctor.DeclaringType == null || ctor.DeclaringType.BaseType != typeof(object)) return false;
            var body = ctor.GetMethodBody();
            var il = body?.GetILAsByteArray();
            // Exact `ldarg.0; call object::.ctor(); ret` (7 bytes, no field initializers or side effects).
            return il != null && il.Length == 7 && il[0] == 0x02 && il[1] == 0x28 && il[6] == 0x2A;
        }
        private void EmitFieldCopyCall(ILGenerator il, FieldInfo field, MethodInfo copyMethod)
        {
            bool isList = field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>);
            bool isImmList = isList && immutableListField != null && immutableListField(field);
            if (isImmList)
            {
                var elemType = field.FieldType.GenericTypeArguments[0];
                var immCopy = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.CopyImmutableElementsList), BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(elemType);
                il.Emit(OpCodes.Call, immCopy);
            }
            else if (isList && SkipAlias(field.FieldType))
            {
                var elemType = field.FieldType.GenericTypeArguments[0];
                string helperName;
                if (Inline(elemType)) helperName = nameof(SaveSnapshotCopy.CopyNoAliasInlineList);
                else if (!elemType.IsAbstract && !elemType.IsInterface && !elemType.IsValueType && UsesFieldPlan(elemType) && IsPureLeaf(elemType) && SkipAlias(elemType))
                    helperName = nameof(SaveSnapshotCopy.CopyNoAliasPureLeafList);
                else helperName = nameof(SaveSnapshotCopy.CopyNoAliasList);
                var helper = typeof(SaveSnapshotCopy).GetMethod(helperName, BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(elemType);
                il.Emit(OpCodes.Call, helper);
            }
            else if (!field.FieldType.IsValueType && IsImmutableType(field.FieldType))
            {
                var immRef = typeof(SaveSnapshotCopy).GetMethod(nameof(SaveSnapshotCopy.CopyImmutableExact), BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(field.FieldType);
                il.Emit(OpCodes.Call, immRef);
            }
            else
            {
                il.Emit(OpCodes.Callvirt, copyMethod);
                il.Emit(OpCodes.Unbox_Any, field.FieldType);
            }
        }
        internal Func<T, T> GetDirectLeafCloner<T>() where T : class =>
            directCloners.TryGetValue(typeof(T), out var d) ? d as Func<T, T> : null;
        internal Func<SaveSnapshotCopy, T, T> GetDirectCloner<T>() where T : class =>
            directCloners.TryGetValue(typeof(T), out var d) ? d as Func<SaveSnapshotCopy, T, T> : null;
        private static object DirectValueDictionaryPlan<K, V>(SaveSnapshotCopy c, object value) where V : class
        {
            var a = (Dictionary<K, V>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Dictionary<K, V>(a.Comparer); c.Remember(a, empty); return empty; }
            var b = new Dictionary<K, V>(n, a.Comparer); c.Remember(a, b);
            var cloner = c.GetDirectCloner<V>();
            var expected = typeof(V);
            if (cloner != null && c.AtTopLevel)
            {
                foreach (var x in a)
                {
                    var v = x.Value;
                    if (v == null) b.Add(x.Key, null);
                    else if (v.GetType() == expected) b.Add(x.Key, cloner(c, v));
                    else b.Add(x.Key, (V)c.Copy(v));
                }
            }
            else
            {
                foreach (var x in a) b.Add(x.Key, (V)c.Copy(x.Value));
            }
            return b;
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
            var b = a.Length == 0 ? Array.Empty<T>() : (T[])a.Clone();
            c.Remember(a, b);
            return b;
        }
        private static object RefArrayPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (T[])value; c.Elements(a.Length);
            if (a.Length == 0) { var empty = Array.Empty<T>(); c.Remember(a, empty); return empty; }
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
        private static object NoAliasInlineListPlan<T>(SaveSnapshotCopy c, object value) => c.CopyNoAliasInlineList((List<T>)value);
        private static object NoAliasPureLeafListPlan<T>(SaveSnapshotCopy c, object value) where T : class => c.CopyNoAliasPureLeafList((List<T>)value);
        private static object NoAliasListPlan<T>(SaveSnapshotCopy c, object value) => c.CopyNoAliasList((List<T>)value);
        private static object ImmutableListPlan<T>(SaveSnapshotCopy c, object value) where T : class
        {
            var a = (List<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new List<T>(); c.Remember(a, empty); return empty; }
            var b = new List<T>(n); c.Remember(a, b);
            var expected = typeof(T);
            for (int i = 0; i < n; i++)
            {
                var x = a[i];
                if (x == null || x.GetType() == expected && c.CheckImmutableElement(x)) { b.Add(x); if (x != null) c.CountShared(); }
                else b.Add((T)c.Copy(x));
            }
            return b;
        }
        private static object PureLeafListPlan<T>(SaveSnapshotCopy c, object value) where T : class
        {
            var a = (List<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new List<T>(); c.Remember(a, empty); return empty; }
            var b = new List<T>(n); c.Remember(a, b);
            var expected = typeof(T);
            bool skipElemAlias = c.SkipAlias(expected) && c.AtTopLevel;
            var leafCloner = c.GetDirectLeafCloner<T>();
            if (skipElemAlias && leafCloner != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) { b.Add(null); continue; }
                    if (x.GetType() == expected) { c.CountLeafVisit(); b.Add(leafCloner(x)); }
                    else b.Add((T)c.Copy(x));
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    var x = a[i];
                    if (x == null) { b.Add(null); continue; }
                    if (x.GetType() == expected) b.Add((T)c.CopyPureLeaf(x));
                    else b.Add((T)c.Copy(x));
                }
            }
            return b;
        }
        private static object ListPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (List<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new List<T>(); c.Remember(a, empty); return empty; }
            var b = new List<T>(n); c.Remember(a, b);
            for (int i = 0; i < n; i++) b.Add((T)c.Copy(a[i]));
            return b;
        }
        internal void CheckComparer<T>(IEqualityComparer<T> comparer)
        {
            if (ReferenceEquals(comparer, EqualityComparer<T>.Default) || ReferenceEquals(comparer, StringComparer.Ordinal) || ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase))
            {
                var ct = comparer.GetType();
                if (verifiedComparers.Add(ct)) observed.Add(ct);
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
        private static object DictionaryPlan<K, V>(SaveSnapshotCopy c, object value)
        {
            var a = (Dictionary<K, V>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Dictionary<K, V>(a.Comparer); c.Remember(a, empty); return empty; }
            var b = new Dictionary<K, V>(n, a.Comparer); c.Remember(a, b);
            bool inlineK = c.Inline(typeof(K));
            bool inlineV = c.Inline(typeof(V));
            if (inlineK && inlineV)
                foreach (var x in a) b.Add(x.Key, x.Value);
            else if (inlineK)
                foreach (var x in a) b.Add(x.Key, (V)c.Copy(x.Value));
            else if (inlineV)
                foreach (var x in a) b.Add((K)c.Copy(x.Key), x.Value);
            else
                foreach (var x in a) b.Add((K)c.Copy(x.Key), (V)c.Copy(x.Value));
            return b;
        }
        private static object SetPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (HashSet<T>)value; c.CheckComparer(a.Comparer); int n = a.Count; c.Elements(n);
            var b = new HashSet<T>(a.Comparer); c.Remember(a, b);
            if (n == 0) return b;
            bool inlineT = c.Inline(typeof(T));
            if (inlineT) foreach (var x in a) b.Add(x);
            else foreach (var x in a) b.Add((T)c.Copy(x));
            return b;
        }
        private static object InlineQueuePlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (Queue<T>)value; int n = a.Count; c.Elements(n);
            var b = n == 0 ? new Queue<T>() : new Queue<T>(a);
            c.Remember(a, b);
            return b;
        }
        private static object ImmutableQueuePlan<T>(SaveSnapshotCopy c, object value) where T : class
        {
            var a = (Queue<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Queue<T>(); c.Remember(a, empty); return empty; }
            var b = new Queue<T>(n); c.Remember(a, b);
            var expected = typeof(T);
            foreach (var x in a)
            {
                if (x == null || x.GetType() == expected && c.CheckImmutableElement(x)) { b.Enqueue(x); if (x != null) c.CountShared(); }
                else b.Enqueue((T)c.Copy(x));
            }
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
        private static object StackPlan<T>(SaveSnapshotCopy c, object value)
        {
            var a = (Stack<T>)value; int n = a.Count; c.Elements(n);
            if (n == 0) { var empty = new Stack<T>(); c.Remember(a, empty); return empty; }
            var b = new Stack<T>(n); c.Remember(a, b);
            var items = a.ToArray();
            bool inlineT = c.Inline(typeof(T));
            if (inlineT) for (int i = items.Length - 1; i >= 0; i--) b.Push(items[i]);
            else for (int i = items.Length - 1; i >= 0; i--) b.Push((T)c.Copy(items[i]));
            return b;
        }
    }

    public sealed class SaveSnapshotCopy
    {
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
        private readonly Dictionary<object, object> copies;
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
        public int SharedImmutables { get; private set; }

        public SaveSnapshotCopy(SaveSnapshotSchema schema, double maximumMilliseconds = 250)
            : this(schema, maximumMilliseconds, null, 0) { }

        public SaveSnapshotCopy(SaveSnapshotSchema schema, double maximumMilliseconds, SaveSnapshotCache cache, int initialCapacity = 0)
        {
            this.schema = schema;
            this.cache = cache;
            int cap = initialCapacity > 0 ? Math.Min(initialCapacity, 1048576) : 0;
            copies = cap > 0 ? new Dictionary<object, object>(cap, Identity.Instance) : new Dictionary<object, object>(Identity.Instance);
            if (cache != null)
            {
                ownerScope = new Dictionary<object, int>(Math.Min(Math.Max(cap, 256), 262144), Identity.Instance);
                scopes = new List<CaptureScope>(64);
            }
            deadline = Stopwatch.GetTimestamp() + (long)(maximumMilliseconds * Stopwatch.Frequency / 1000);
        }

        public object Copy(object source)
        {
            if (source == null) return null;
            var type = source.GetType();
            var entry = GetEntry(type);
            if (entry.IsAtomic) return source;
            if (entry.IsImmutable && activeScopeId == 0 && schema.CheckImmutableElement(source))
            {
                SharedImmutables++;
                return source;
            }
            if (entry.SkipAliasTracking && activeScopeId == 0)
            {
                if (entry.IsPureLeaf)
                {
                    if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                        throw new NotSupportedException("Snapshot capture budget exceeded");
                    Objects++;
                    return SaveSnapshotSchema.CloneBox(source);
                }
                if (++depth > 128) { depth--; throw new NotSupportedException("Snapshot graph depth exceeds 128"); }
                try
                {
                    if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                        throw new NotSupportedException("Snapshot capture budget exceeded");
                    return entry.Plan(this, source);
                }
                finally { depth--; }
            }
            if (copies.TryGetValue(source, out var existing))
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
                    copies.Add(source, cached.Clone);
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
                var leaf = SaveSnapshotSchema.CloneBox(source);
                Remember(source, leaf);
                return leaf;
            }

            if (++depth > 128) { depth--; throw new NotSupportedException("Snapshot graph depth exceeds 128"); }
            try
            {
                if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                    throw new NotSupportedException("Snapshot capture budget exceeded");
                return entry.Plan(this, source);
            }
            finally { depth--; }
        }

        internal T CopyImmutableExact<T>(T source) where T : class
        {
            if (source == null) return null;
            if (source.GetType() == typeof(T) && activeScopeId == 0 && schema.CheckImmutableElement(source))
            {
                SharedImmutables++;
                return source;
            }
            return (T)Copy(source);
        }

        internal List<T> CopyImmutableElementsList<T>(List<T> source) where T : class
        {
            if (source == null) return null;
            if (source.GetType() != typeof(List<T>)) return (List<T>)Copy(source);
            if (copies.TryGetValue(source, out var existing)) return (List<T>)existing;
            int n = source.Count;
            Elements(n);
            if (n == 0)
            {
                var empty = new List<T>();
                Remember(source, empty);
                return empty;
            }
            var copy = new List<T>(n);
            Remember(source, copy);
            var expected = typeof(T);
            for (int i = 0; i < n; i++)
            {
                var x = source[i];
                if (x == null || x.GetType() == expected && activeScopeId == 0 && schema.CheckImmutableElement(x))
                {
                    copy.Add(x);
                    if (x != null) SharedImmutables++;
                }
                else
                {
                    copy.Add((T)Copy(x));
                }
            }
            return copy;
        }

        internal List<T> CopyNoAliasInlineList<T>(List<T> source)
        {
            if (source == null) return null;
            if (source.GetType() != typeof(List<T>) || activeScopeId != 0) return (List<T>)Copy(source);
            int n = source.Count;
            Elements(n);
            Objects++;
            return n == 0 ? new List<T>() : new List<T>(source);
        }

        internal List<T> CopyNoAliasPureLeafList<T>(List<T> source) where T : class
        {
            if (source == null) return null;
            if (source.GetType() != typeof(List<T>) || activeScopeId != 0) return (List<T>)Copy(source);
            int n = source.Count;
            Elements(n);
            Objects++;
            if (n == 0) return new List<T>();
            var copy = new List<T>(n);
            var expected = typeof(T);
            var leafCloner = schema.GetDirectLeafCloner<T>();
            if (leafCloner != null)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = source[i];
                    if (x == null) { copy.Add(null); continue; }
                    if (x.GetType() == expected)
                    {
                        if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                            throw new NotSupportedException("Snapshot capture budget exceeded");
                        Objects++;
                        copy.Add(leafCloner(x));
                    }
                    else copy.Add((T)Copy(x));
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    var x = source[i];
                    if (x == null) { copy.Add(null); continue; }
                    if (x.GetType() == expected)
                    {
                        if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                            throw new NotSupportedException("Snapshot capture budget exceeded");
                        Objects++;
                        copy.Add((T)SaveSnapshotSchema.CloneBox(x));
                    }
                    else copy.Add((T)Copy(x));
                }
            }
            return copy;
        }

        internal List<T> CopyNoAliasList<T>(List<T> source)
        {
            if (source == null) return null;
            if (source.GetType() != typeof(List<T>) || activeScopeId != 0) return (List<T>)Copy(source);
            int n = source.Count;
            Elements(n);
            Objects++;
            if (n == 0) return new List<T>();
            var copy = new List<T>(n);
            for (int i = 0; i < n; i++) copy.Add((T)Copy(source[i]));
            return copy;
        }

        internal bool AtTopLevel => activeScopeId == 0;
        internal bool SkipAlias(Type t) => schema.SkipAlias(t);
        internal Func<T, T> GetDirectLeafCloner<T>() where T : class => schema.GetDirectLeafCloner<T>();
        internal Func<SaveSnapshotCopy, T, T> GetDirectCloner<T>() where T : class => schema.GetDirectCloner<T>();
        internal void CountObjectOnly() => Objects++;
        internal void CountLeafVisit()
        {
            if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                throw new NotSupportedException("Snapshot capture budget exceeded");
            Objects++;
        }
        internal int TrackedAliasCount => copies.Count;

        internal object CopyPureLeaf(object source)
        {
            if (copies.TryGetValue(source, out var existing))
            {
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
                        scopes[activeScopeId - 1].Disqualified = true;
                    }
                }
                return existing;
            }
            if (++visits > 2000000 || (visits & 1023) == 0 && Stopwatch.GetTimestamp() > deadline)
                throw new NotSupportedException("Snapshot capture budget exceeded");
            var clone = SaveSnapshotSchema.CloneBox(source);
            Remember(source, clone);
            return clone;
        }

        internal bool CheckImmutableElement(object elem) => activeScopeId == 0 && schema.CheckImmutableElement(elem);
        internal void CountShared() => SharedImmutables++;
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
            copies.Add(source, destination);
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
