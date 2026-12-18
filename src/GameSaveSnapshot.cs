using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using OdinSerializer;
using OdinSerializer.Utilities;
using Player.SaveSystem;

namespace CityPerformance
{
    internal static class GameSaveSnapshot
    {
        private static readonly SaveGameSerializationPolicy policy = new SaveGameSerializationPolicy();
        // The assemblies whose record types may appear in the save graph. Which game version may use background
        // autosaves at all is the game version gate (PerformanceMod.Verified); this set only limits the record types.
        private static readonly HashSet<string> recordAssemblies = new HashSet<string>(StringComparer.Ordinal) {
            "BigAmbitions", "BigAmbitions.Items", "DayNightCycle", "HGExtensions", "BigAmbitions.InteriorDesigner",
            "BigAmbitions.Characters", "BigAmbitions.Neighborhoods", "UnityEngine.CoreModule", "OdinSerializer"
        };
        // Odin formatters a field-plan record may resolve to on the worker. Anything else refuses the capture.
        private static readonly string[] auditedFormatters = {
            "OdinSerializer.ReflectionFormatter`1", "OdinSerializer.FormatterEmitter+RuntimeEmittedFormatter`1", "OdinSerializer.EmptyTypeFormatter`1", "OdinSerializer.Color32Formatter"
        };
        internal static SaveSnapshotSchema Schema;
        private static readonly HashSet<Type> warmed = new HashSet<Type>();
        // Formally audited (IL stfld scan across all 7 game assemblies): these exact record types are
        // strictly write-once at construction/midnight and never mutated in place afterward.
        // Sharing exact-type instances avoids cloning ~480K–550K objects while keeping 100% Odin
        // ReferenceNode identity parity (including Address aliases across buildings/transactions/summaries).
        private static readonly Type[] immutableSnapshotTypes = {
            typeof(Address),
            typeof(SerializedInteriorDesign),
            typeof(Entities.OrderHistoryEntry),
            typeof(Entities.FinancialSummary),
            typeof(Transaction),
        };
        // Strictly parent-owned record/list types (verified 0 cross-references in SaveProbe + guarded by runtime
        // byte-match validation). Skipping global ReferenceEquals dictionary tracking for these types shrinks the
        // tracking dictionary ~20x (L2-cache resident) and eliminates ~340K hash lookups/inserts per autosave.
        private static readonly Type[] noAliasSnapshotTypes = {
            typeof(Entities.DirtSpot),
            typeof(BigAmbitions.Items.ItemInstance),
            typeof(BigAmbitions.Items.CustomColor),
            typeof(BigAmbitions.Items.CargoInstance),
            typeof(AttachableChild),
            typeof(BigAmbitions.Items.NestedCargoInstance),
            typeof(WorkShift),
            typeof(OpeningHourSlot),
            typeof(BigAmbitions.Characters.Skills.Skill),
            typeof(CharacterData),
            typeof(Entities.EmployeeComplaintData),
            typeof(Entities.CandidateInfo),
            typeof(BigAmbitions.Characters.Appearance.AppearanceElementData),
            typeof(BigAmbitions.Characters.FacialBlendshape),
            typeof(List<Entities.DirtSpot>),
            typeof(List<BigAmbitions.Items.CargoInstance>),
            typeof(List<AttachableChild>),
            typeof(List<int>),
            typeof(List<SerializableVector3>),
            typeof(List<BigAmbitions.Items.NestedCargoInstance>),
            typeof(List<BigAmbitions.Characters.Appearance.AppearanceElementData>),
            typeof(List<BigAmbitions.Characters.FacialBlendshape>),
            typeof(List<BigAmbitions.Characters.Skills.Skill>),
            typeof(List<BigAmbitions.DayNightCycle.DayOfWeekOrdered>),
            typeof(List<WorkShift>),
            typeof(List<OpeningHourSlot>),
        };
        private static bool IsImmutableListField(FieldInfo field) =>
            field != null && field.DeclaringType == typeof(BuildingRegistration) && field.Name == "unprocessedCompletedOrders";
        private static bool AllowImmutableElement(object elem)
        {
            if (elem is Order order) return order.completed;
            if (elem is Transaction tx && tx.transactionData != null)
            {
                Schema?.CheckComparer(tx.transactionData.Comparer);
            }
            return true;
        }
        internal static void Initialize()
        {
            if (!PerformanceMod.Verified) throw new NotSupportedException("Game version gate is off");
            string shape = CheckShape();
            if (shape != null) throw new NotSupportedException("Unexpected save shape: " + shape);
            Schema = new SaveSnapshotSchema(Fields, typeof(GameInstance), immutableSnapshotTypes, IsImmutableListField, AllowImmutableElement, noAliasSnapshotTypes);
            warmed.Clear();
            Schema.Prepare(typeof(GameInstance));
        }
        // The members the snapshot and its worker rely on beyond compile-time bindings. Before the game version gate
        // these were held fixed by assembly digests; now they are checked by shape, and any surprise refuses.
        internal static string CheckShape()
        {
            foreach (var name in recordAssemblies)
                if (Assembly.Load(name) == null) return "missing assembly " + name;
            var odin = typeof(SerializationUtility).Assembly;
            if (!typeof(ISerializationPolicy).IsAssignableFrom(typeof(SaveGameSerializationPolicy)) || typeof(SaveGameSerializationPolicy).GetConstructor(Type.EmptyTypes) == null)
                return "SaveGameSerializationPolicy is not a constructible Odin policy";
            var game = typeof(GameInstance);
            if (!game.IsClass || game.IsAbstract || typeof(UnityEngine.Object).IsAssignableFrom(game) || game.GetConstructor(Type.EmptyTypes) == null)
                return "GameInstance is not a plain constructible class";
            var emitted = AccessTools.Field(typeof(FormatterEmitter), "runtimeEmittedAssembly");
            if (emitted == null || !emitted.IsStatic || !typeof(Assembly).IsAssignableFrom(emitted.FieldType))
                return "FormatterEmitter.runtimeEmittedAssembly is missing or not a static Assembly";
            foreach (var name in auditedFormatters)
                if (odin.GetType(name, false) == null) return "missing Odin formatter " + name;
            // Enum values are compiled into this assembly; a renumbered enum would silently pick another member.
            if (Enum.GetName(typeof(DataFormat), DataFormat.Binary) != "Binary" || Enum.GetName(typeof(ErrorHandlingPolicy), ErrorHandlingPolicy.ThrowOnErrors) != "ThrowOnErrors" ||
                Enum.GetName(typeof(LoggingPolicy), LoggingPolicy.LogWarningsAndErrors) != "LogWarningsAndErrors")
                return "Odin format or policy enums changed";
            return null;
        }
        internal static void PrepareWorker()
        {
            SaveSerializationGate.Run(() =>
            {
                string diagnostic = null;
                UnityEngine.Application.LogCallback observer = (message, stack, kind) => {
                    if (kind != UnityEngine.LogType.Log) diagnostic = diagnostic ?? message;
                };
                UnityEngine.Application.logMessageReceived += observer;
                try
                {
                    foreach (var type in Schema.WarmTypes)
                    {
                        if (warmed.Contains(type)) continue;
                        Serializer.Get(type);
                        if (!FormatterUtilities.IsPrimitiveType(type))
                            foreach (bool weak in new[] { false, true })
                            {
                                var formatter = FormatterLocator.GetFormatter(type, policy, weak).GetType();
                                if (SaveSnapshotSchema.UsesFieldPlan(type) && type.Assembly != typeof(object).Assembly)
                                {
                                    var definition = formatter.IsGenericType ? formatter.GetGenericTypeDefinition() : formatter;
                                    string name = definition.FullName;
                                    if (definition.Assembly != typeof(SerializationUtility).Assembly ||
                                        !(name == auditedFormatters[0] || name == auditedFormatters[1] ||
                                          name == auditedFormatters[2] || type == typeof(UnityEngine.Color32) && name == auditedFormatters[3]))
                                        throw new NotSupportedException("Unaudited record formatter: " + type.FullName + " -> " + formatter.FullName);
                                }
                            }
                        if (diagnostic != null) throw new NotSupportedException("Save formatter warmup diagnostic: " + diagnostic);
                        warmed.Add(type);
                    }
                }
                finally { UnityEngine.Application.logMessageReceived -= observer; }
            });
        }
        internal static FieldInfo[] Fields(Type type)
        {
            if (!recordAssemblies.Contains(type.Assembly.GetName().Name) ||
                typeof(UnityEngine.Object).IsAssignableFrom(type) ||
                typeof(ISelfFormatter).IsAssignableFrom(type) || typeof(ISerializable).IsAssignableFrom(type) ||
                type.Assembly == typeof(UnityEngine.Color32).Assembly && type != typeof(UnityEngine.Color32) ||
                typeof(UnityEngine.ISerializationCallbackReceiver).IsAssignableFrom(type))
                throw new NotSupportedException("Unaudited or Unity-backed save record: " + type.FullName);
            for (Type t = type; t != null; t = t.BaseType)
                foreach (var method in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (method.IsDefined(typeof(OnSerializingAttribute), true) || method.IsDefined(typeof(OnSerializedAttribute), true))
                        throw new NotSupportedException("Save serialization callback: " + type.FullName);
            return FormatterUtilities.GetSerializableMembers(type, policy).Select(m => (m as FieldInfo ??
                throw new NotSupportedException("Save property requires audit: " + type.FullName + "." + m.Name)).DeAliasField()).ToArray();
        }
        internal static string LastForeignReason;
        internal static bool ForeignFormatterOrMultiplayer()
        {
            LastForeignReason = null;
            var odin = typeof(SerializationUtility).Assembly;
            // Odin patches by other owners refuse unless ForeignPatchCatalog.AutosaveOdin accepts the whole set
            // (today only the agent rig's serialize hold, and only with the rig runtime loaded).
            var odinPatched = new List<MethodBase>();
            foreach (var method in Harmony.GetAllPatchedMethods())
            {
                if (method.DeclaringType?.Assembly != odin) continue;
                var info = Harmony.GetPatchInfo(method);
                if (info != null && info.Owners.Any(owner => owner != PerformanceMod.Id)) odinPatched.Add(method);
            }
            if (odinPatched.Count > 0 &&
                ForeignPatches.Decide(ForeignPatchCatalog.AutosaveOdin, "AUTOSAVE Odin", odinPatched.ToArray(), out var odinDecision))
            {
                LastForeignReason = "odin-patch " + (odinDecision?.Summary ?? "unreadable Odin patch data");
                return true;
            }
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (MidnightCleanup.IsMultiplayerAssembly(assembly.GetName().Name))
                {
                    LastForeignReason = "multiplayer " + assembly.GetName().Name;
                    return true;
                }
                if (assembly == odin) continue;
                // Only the exact runtime assembly emitted by the audited Odin emitter and the
                // runtime's exact anonymous DynamicMethod host assembly (verified by reference
                // identity, not simple name) can bypass GetCustomAttributesData(). Other dynamic
                // assemblies are inspected via GetCustomAttributesData() and fail closed if unreadable.
                try
                {
                    if (assembly.IsDynamic &&
                        (ReferenceEquals(assembly, AccessTools.Field(typeof(FormatterEmitter), "runtimeEmittedAssembly")?.GetValue(null)) ||
                         ReferenceEquals(assembly, SaveSnapshotSchema.DynamicMethodHostAssembly)))
                        continue;
                    foreach (var attribute in assembly.GetCustomAttributesData())
                        if (attribute.AttributeType.Namespace == "OdinSerializer" && attribute.AttributeType.Name.StartsWith("RegisterFormatter", StringComparison.Ordinal))
                        {
                            LastForeignReason = "odin-attr " + assembly.GetName().Name + " " + attribute.AttributeType.Name;
                            return true;
                        }
                }
                catch (Exception e) { throw new NotSupportedException("Cannot inspect save formatter registrations in " + assembly.FullName, e); }
            }
            return false;
        }
        private sealed class WorkerLogger : ILogger
        {
            internal string Issue;
            public void LogWarning(string warning) { Issue = Issue ?? warning; throw new InvalidOperationException("Save serializer warning: " + warning); }
            public void LogError(string error) { Issue = Issue ?? error; throw new InvalidOperationException("Save serializer error: " + error); }
            public void LogException(Exception exception) { Issue = Issue ?? exception.ToString(); throw new InvalidOperationException("Save serializer exception", exception); }
        }
        internal static void Serialize(Stream stream, GameInstance snapshot)
        {
            // Never use the base game's static SerializationContext or its Unity logger.
            var context = new SerializationContext();
            var logger = new WorkerLogger();
            context.Config.SerializationPolicy = policy;
            context.Config.DebugContext.Logger = logger;
            context.Config.DebugContext.ErrorHandlingPolicy = ErrorHandlingPolicy.ThrowOnErrors;
            context.Config.DebugContext.LoggingPolicy = LoggingPolicy.LogWarningsAndErrors;
            try { SerializationUtility.SerializeValue(snapshot, stream, DataFormat.Binary, context); }
            catch (Exception e) when (logger.Issue != null) { throw new InvalidOperationException("Save serializer diagnostic: " + logger.Issue, e); }
        }
    }
}
