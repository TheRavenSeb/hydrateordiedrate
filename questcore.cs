using HarmonyLib;
using Il2Cpp;
using Il2CppAlta;
using Il2CppAlta.Console;
using Il2CppAlta.Core;
using Il2CppAlta.Global;
using Il2CppAlta.Liquid;
using Il2CppAlta.Networking;
using Il2CppAlta.Networking.Scripts;
using Il2CppAlta.Networking.Scripts.Player;
using Il2CppAlta.Networking.Servers;
using Il2CppAlta.Serialization;
using Il2CppAlta.StatSystem;
using System.Reflection;
using Il2CppATT.PlayerStates;
using MelonLoader;
using Il2CppSystem.Globalization;
using UnityEngine;
using Object = UnityEngine.Object;
using Stream = Il2CppAlta.Serialization.Stream;

[assembly: MelonInfo(typeof(hydrateordierate.Mod), "Hydrate or Dierate", "0.0.3", "TheRavenSeb")]
[assembly: MelonGame("Alta", "Att_Quest")]

namespace hydrateordierate
{
    public class Mod : MelonMod
    {
        public const int Type = 40;


        public override void OnInitializeMelon()
        {
           
            HarmonyLib.Harmony harmony = new HarmonyLib.Harmony("theravenseb.hydrateordierate");



            harmony.Patch(AccessTools.Method(typeof(ConnectToServerUtility), "SetupConnectionToServer"),
                postfix: new HarmonyMethod(typeof(ClientSide).GetMethod("OnConnection")));
        }



        public override void OnUpdate()
        {
            ThirstStatSystem.Tick();
            ClientSide.Tick();
        }

        public static void Codec(Stream s, ref uint kind, ref uint level)
        {
            s.SerializeBits(ref kind, 8);
            s.SerializeBits(ref level, 16);
        }

        public static void Send(Connection c, uint kind, uint level)
        {
            c.Send(null, (MessageType)Type,
                Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<SerializeConnectionMethod>(
                    new System.Action<Connection, Stream>((x, s) => Codec(s, ref kind, ref level))));
        } 
    }


    static class ThirstStatSystem
    {
        public const string Name = "thirst";
        const uint Hash = 0x48594452u;
        const float Maximum = 100f;
        static bool registered;
        static bool prefabsDone;
        static bool failed;
        static float retryAt;
        static float nextDiagnosticAt;
        public static StatDefinition Definition { get; private set; }

        public static void Tick()
        {
            if (failed || (registered && prefabsDone) || Time.time < retryAt) return;
            retryAt = Time.time + 0.5f;
            try
            {
                if (!registered && !Register()) ReportWaiting("the stat registry");
                else if (!prefabsDone && !PatchPrefabs()) ReportWaiting("the player prefabs");
            }
            catch (Exception e)
            {
                Fail(e.GetType().Name + ": " + e.Message);
            }
        }

        static bool Register()
        {
            HashedGeneralValue<StatDefinition>.CheckItems();
            Type hashedType = typeof(HashedGeneralValue<StatDefinition>);
            FieldInfo itemsField = FindField(hashedType, "items");
            FieldInfo namesField = FindField(hashedType, "itemsByName");
            FieldInfo hashField = FindField(typeof(StatDefinition), "hash");
            FieldInfo nameField = FindField(typeof(StatDefinition), "statName");
            FieldInfo saveField = FindField(typeof(StatDefinition), "isSaveSerialized");
            FieldInfo syncField = FindField(typeof(StatDefinition), "changeToSync");
            FieldInfo notchField = FindField(typeof(StatDefinition), "notchValue");
            FieldInfo commandRangeField = FindField(typeof(StatDefinition), "commandMinimumAndMaximumValues");
            if (itemsField == null || namesField == null || hashField == null || nameField == null ||
                saveField == null || syncField == null || notchField == null || commandRangeField == null)
                throw new MissingFieldException("a stat registry or StatDefinition field was not found");

            Il2CppSystem.Object itemsObject = itemsField.GetValue(null) as Il2CppSystem.Object;
            Il2CppSystem.Collections.Generic.Dictionary<uint, StatDefinition> items =
                itemsObject == null ? null : itemsObject.TryCast<Il2CppSystem.Collections.Generic.Dictionary<uint, StatDefinition>>();
            if (items == null || items.Count == 0) return false;
            Il2CppSystem.Object namesObject = namesField.GetValue(null) as Il2CppSystem.Object;
            Il2CppSystem.Collections.Generic.Dictionary<string, StatDefinition> names =
                namesObject == null ? null : namesObject.TryCast<Il2CppSystem.Collections.Generic.Dictionary<string, StatDefinition>>();
            if (items.ContainsKey(Hash) || (names != null && names.ContainsKey(Name)))
                throw new InvalidOperationException("stat hash or name is already registered");
            foreach (StatDefinition existing in items.Values)
            {
                if (existing != null &&
                    (string.Equals(existing.Name, Name, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(existing.name, Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("a stat named '" + Name + "' already exists (hash " + existing.Hash + ")");
            }

            StatDefinition definition = ScriptableObject.CreateInstance<StatDefinition>();
            definition.name = Name;
            definition.hideFlags = HideFlags.HideAndDontSave;
            hashField.SetValue(definition, Convert.ChangeType(Hash, hashField.FieldType));
            nameField.SetValue(definition, Name);
            saveField.SetValue(definition, true);
            SetNumeric(syncField, definition, 0.01f);
            SetNumeric(notchField, definition, 1f);
            commandRangeField.SetValue(definition, Activator.CreateInstance(commandRangeField.FieldType, true));

            items.Add(Hash, definition);
            if (names != null) names.Add(Name, definition);
            Definition = definition;
            registered = true;
            MelonLogger.Msg("Hydrate or Dierate: registered native thirst stat (hash " + Hash + ").");
            return true;
        }

        static bool PatchPrefabs()
        {
            PlayerControllerPrefabs prefabs = GlobalSettings<PlayerControllerPrefabs>.Instance;
            if (prefabs == null) return false;

            Il2CppSystem.Collections.Generic.List<StatManager> managers = FindPlayerManagers(prefabs);
            Il2CppSystem.Collections.Generic.List<StatManager> populated = new Il2CppSystem.Collections.Generic.List<StatManager>();
            List<string> emptyManagers = new List<string>();
            foreach (StatManager manager in managers)
            {
                Il2CppSystem.Collections.Generic.List<StatDefinitionApplication> applications = manager.DefinitionApplications;
                if (applications != null && applications.Count == 0)
                {
                    emptyManagers.Add(manager.name);
                    continue;
                }
                if (applications == null)
                    throw new InvalidOperationException("a player StatManager prefab has no definition list");
                populated.Add(manager);
            }
            if (populated.Count == 0)
                throw new InvalidOperationException("no player controller prefab has a StatManager with stats");

            List<int> counts = new List<int>();
            foreach (StatManager manager in populated)
            {
                Il2CppSystem.Collections.Generic.List<StatDefinitionApplication> applications = manager.DefinitionApplications;
                foreach (StatDefinitionApplication application in applications)
                {
                    if (application == null)
                        throw new InvalidOperationException("a player StatManager prefab has an empty definition slot");
                    if (application.Definition == Definition)
                        throw new InvalidOperationException("a player StatManager prefab already contains the thirst stat");
                }
                int count = applications.Count;
                if (Stream.CalculateRequiredBits((uint)count) !=
                    Stream.CalculateRequiredBits((uint)(count + 1)))
                    throw new InvalidOperationException("a StatManager prefab has " + count +
                        " stats; adding thirst would widen the stat sync index");
                if (!counts.Contains(count)) counts.Add(count);
            }

            Il2CppSystem.Collections.Generic.List<Il2CppSystem.Collections.Generic.List<StatDefinitionApplication>> additions =
                new Il2CppSystem.Collections.Generic.List<Il2CppSystem.Collections.Generic.List<StatDefinitionApplication>>();
            foreach (StatManager manager in populated)
            {
                StatDefinitionApplication application = new StatDefinitionApplication(Definition, Maximum);
                application.Name = Name;
                SetNumericMember(application, "defaultMinimumValue", 0f);
                SetNumericMember(application, "defaultMaximumValue", Maximum);
                Il2CppSystem.Collections.Generic.List<StatDefinitionApplication> addition =
                    new Il2CppSystem.Collections.Generic.List<StatDefinitionApplication>();
                addition.Add(application);
                additions.Add(addition);
            }
            for (int i = 0; i < populated.Count; i++)
                foreach (StatDefinitionApplication application in additions[i])
                    populated[i].DefinitionApplications.Add(application);

            prefabsDone = true;
            counts.Sort();
            List<string> countNames = new List<string>();
            foreach (int count in counts) countNames.Add(count.ToString());
            MelonLogger.Msg("Hydrate or Dierate: added thirst to " + populated.Count +
                " player StatManager prefab(s); vanilla counts " + string.Join("/", countNames.ToArray()) +
                (emptyManagers.Count == 0 ? "." : "; left " + emptyManagers.Count + " zero-stat manager(s) unchanged."));
            return true;
        }

        static Il2CppSystem.Collections.Generic.List<StatManager> FindPlayerManagers(PlayerControllerPrefabs prefabs)
        {
            Il2CppSystem.Collections.Generic.List<StatManager> managers = new Il2CppSystem.Collections.Generic.List<StatManager>();
            HashSet<int> seen = new HashSet<int>();
            for (Type type = typeof(PlayerControllerPrefabs); type != null; type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Component component = field.GetValue(prefabs) as Component;
                    if (component == null) continue;
                    foreach (StatManager manager in component.GetComponentsInChildren<StatManager>(true))
                        if (manager != null && seen.Add(manager.GetInstanceID())) managers.Add(manager);
                }
            }
            return managers;
        }

        static void ReportWaiting(string reason)
        {
            if (Time.time < nextDiagnosticAt) return;
            nextDiagnosticAt = Time.time + 30f;
            MelonLogger.Warning("Hydrate or Dierate: waiting to register native thirst stat: " + reason);
        }

        static Type FindType(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name, false);
                if (type != null) return type;
            }
            return null;
        }

        static FieldInfo FindField(Type type, string name)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }

        static object GetMemberValue(Type type, object target, string name)
        {
            FieldInfo field = FindField(type, name);
            if (field != null) return field.GetValue(target);
            for (Type current = type; current != null; current = current.BaseType)
            {
                PropertyInfo property = current.GetProperty(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (property != null) return property.GetValue(target, null);
            }
            return null;
        }

        static void SetNumeric(FieldInfo field, object target, float value)
        {
            field.SetValue(target, Convert.ChangeType(value, field.FieldType));
        }

        static void SetNumericMember(object target, string name, float value)
        {
            FieldInfo field = FindField(target.GetType(), name);
            if (field == null) throw new MissingFieldException(target.GetType().FullName, name);
            field.SetValue(target, Convert.ChangeType(value, field.FieldType));
        }

        static void Fail(string reason)
        {
            failed = true;
            MelonLogger.Error("Hydrate or Dierate: native thirst stat install stopped: " + reason);
        }
    }
    public static class ClientSide
    {
        sealed class BarCopy
        {
            public StatBar Hunger;
            public GameObject Bar;
            public Material Material;
            public readonly List<Material> Owned = new List<Material>();
            public Transform NotchParent;
            public readonly List<StatBarNotch> Notches = new List<StatBarNotch>();
            public Material Reached;
            public Material Unreached;
            public float NotchCap = -1f;
        }

        const float BarMaximum = 100f;
        static readonly Vector3 BarOffset = new Vector3(-0.015f, 0f, 0f);
        static readonly Color FillColor = new Color(0.1f, 0.55f, 0.81f);
        static readonly List<BarCopy> bars = new List<BarCopy>();
        static readonly FieldInfo trackedStatField = FindField(typeof(StatBar), "trackedStatDefinition");
        static readonly FieldInfo cornersField = FindField(typeof(StatBarSimple), "corners");
        static readonly FieldInfo notchPrefabField = FindField(typeof(StatBar), "notchPrefab");
        static readonly FieldInfo notchParentField = FindField(typeof(StatBar), "notchParentTransform");
        static readonly FieldInfo angleWidthField = FindField(typeof(StatBar), "angleWidth");
        static readonly FieldInfo reachedField = FindField(typeof(StatBar), "reachedMaterial");
        static readonly FieldInfo unreachedField = FindField(typeof(StatBar), "unreachedMaterial");
        static float nextScan;
        static float nextBarDiagnosticAt;
        static float nextBuildFailureDiagnosticAt;
        static float nextStatDiagnosticAt;
        static PlayerController barOwner;

        public static void Tick()
        {
            PlayerController controller = PlayerController.Current;
            if (barOwner != null && barOwner != controller) RemoveBars();
            Player player = controller == null ? null : controller.NetworkPlayer;
            if (ThirstStatSystem.Definition == null || player == null || controller.Health == null || controller.Health.StatManager == null) return;

            Stat thirst;
            if (!controller.Health.StatManager.GetStat(ThirstStatSystem.Name, out thirst) || thirst == null)
            {
                if (Time.time >= nextStatDiagnosticAt)
                {
                    nextStatDiagnosticAt = Time.time + 30f;
                    MelonLogger.Warning("Hydrate or Dierate: this client player has no native thirst stat; ensure the mod is installed on both client and server before joining.");
                }
                return;
            }

            if (!Ready()) return;
            float fraction = Mathf.Clamp01(thirst.Value / BarMaximum);
            foreach (BarCopy copy in bars)
            {
                copy.Material.SetColor("_FillColor", FillColor);
                copy.Material.SetFloat("_FillProgress", fraction);
                copy.Material.SetFloat("_NegativeChangeProgress", fraction);
                copy.Material.SetFloat("_PositiveChangeProgress", 0f);
                float alpha = copy.Hunger.Material == null ? 1f : copy.Hunger.Material.GetFloat("_AlphaLimit");
                foreach (Material material in copy.Owned)
                    if (material != null) material.SetFloat("_AlphaLimit", alpha);
                UpdateNotches(copy, fraction, BarMaximum, alpha);
            }
        }

        static bool Ready()
        {
            foreach (BarCopy copy in bars)
            {
                if (copy.Bar == null || copy.Hunger == null)
                {
                    RemoveBars();
                    break;
                }
            }
            if (bars.Count < 2 && Time.realtimeSinceStartup >= nextScan)
            {
                nextScan = Time.realtimeSinceStartup + 1f;
                Scan();
            }
            return bars.Count > 0;
        }

        static void Scan()
        {
            PlayerController controller = PlayerController.Current;
            if (controller == null) return;
            if (trackedStatField == null)
            {
                ReportBarProblem("StatBarBase.trackedStatDefinition was not found");
                return;
            }

            foreach (StatBar bar in controller.GetComponentsInChildren<StatBar>(true))
            {
                if (bar == null || bar.gameObject == null || bar.transform == null) continue;
                StatDefinition definition = trackedStatField.GetValue(bar) as StatDefinition;
                if (definition == null || definition.Name != "hunger" || bar.Material == null || Has(bar)) continue;
                BarCopy copy;
                try
                {
                    copy = Build(bar);
                }
                catch (NullReferenceException exception)
                {
                    ReportBuildFailure(exception);
                    continue;
                }
                catch (MissingReferenceException exception)
                {
                    ReportBuildFailure(exception);
                    continue;
                }
                if (copy == null) continue;
                bars.Add(copy);
                barOwner = controller;
                MelonLogger.Msg("Hydrate or Dierate: placed thirst bar next to hunger (" + bars.Count + " wrist bar(s)).");
            }

            if (bars.Count == 0) ReportBarProblem("no active hunger StatBar found yet; retrying after the local HUD initializes");
        }

        static bool Has(StatBar bar)
        {
            foreach (BarCopy copy in bars)
                if (copy.Hunger == bar) return true;
            return false;
        }

        static BarCopy Build(StatBar source)
        {
            if (source == null || source.gameObject == null || source.transform == null) return null;
            Transform sourceRoot = source.transform;
            Transform sourceParent;
            try
            {
                sourceParent = sourceRoot.parent;
            }
            catch (NullReferenceException)
            {
                ReportBarProblem("a hunger bar was destroyed while the wrist bars were being scanned");
                return null;
            }

            HashSet<string> keepPaths = new HashSet<string>();

            Transform sourceNotchParent = notchParentField == null ? null : notchParentField.GetValue(source) as Transform;
            string notchPath = PathFrom(sourceRoot, sourceNotchParent);

            GameObject clone = Object.Instantiate(source.gameObject, sourceParent);
            clone.name = "Hydrate or Dierate Thirst Bar";
            foreach (MonoBehaviour behaviour in clone.GetComponentsInChildren<MonoBehaviour>(true))
                Object.DestroyImmediate(behaviour);

            Renderer rootRenderer = clone.GetComponent<Renderer>();
            if (rootRenderer == null)
            {
                Object.Destroy(clone);
                ReportBarProblem("the cloned hunger bar has no root Renderer");
                return null;
            }

            Transform notchParent = Follow(clone.transform, notchPath ?? string.Empty) ?? clone.transform;
            List<Transform> remove = new List<Transform>();
            List<string> removePaths = new List<string>();
            foreach (Transform child in clone.GetComponentsInChildren<Transform>(true))
            {
                if (child == clone.transform) continue;
                string path = PathFrom(clone.transform, child);
                bool keep = false;
                foreach (string keepPath in keepPaths)
                    if (keepPath == path || keepPath.StartsWith(path + "/") || path.StartsWith(keepPath + "/")) keep = true;
                if (notchPath != null && (notchPath == path || notchPath.StartsWith(path + "/"))) keep = true;
                if (!keep)
                {
                    remove.Add(child);
                    removePaths.Add(path);
                }
            }
            for (int i = 0; i < remove.Count; i++)
            {
                string path = removePaths[i];
                if (string.IsNullOrEmpty(path)) continue;
                bool ancestorRemoved = false;
                foreach (string candidate in removePaths)
                    if (candidate != path && path.StartsWith(candidate + "/")) ancestorRemoved = true;
                bool containsNotch = notchPath != null && (notchPath == path || notchPath.StartsWith(path + "/"));
                if (!ancestorRemoved && !containsNotch) Object.DestroyImmediate(remove[i].gameObject);
            }
            if (notchParent != clone.transform)
                for (int i = notchParent.childCount - 1; i >= 0; i--) Object.DestroyImmediate(notchParent.GetChild(i).gameObject);

            BarCopy copy = new BarCopy();
            copy.Hunger = source;
            copy.Bar = clone;
            copy.NotchParent = notchParent;
            Material barMaterial = new Material(source.Material);
            barMaterial.SetColor("_FillColor", FillColor);
            barMaterial.SetFloat("_PositiveChangeProgress", 0f);
            rootRenderer.sharedMaterial = barMaterial;
            copy.Material = barMaterial;
            copy.Owned.Add(barMaterial);

            foreach (Renderer renderer in clone.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == rootRenderer || renderer.sharedMaterial == null) continue;
                Material material = new Material(renderer.sharedMaterial);
                renderer.sharedMaterial = material;
                copy.Owned.Add(material);
            }

            Material reached = reachedField == null ? null : reachedField.GetValue(source) as Material;
            Material unreached = unreachedField == null ? null : unreachedField.GetValue(source) as Material;
            if (reached != null) copy.Reached = new Material(reached);
            if (unreached != null) copy.Unreached = new Material(unreached);
            clone.transform.localPosition = source.transform.localPosition + BarOffset;
            LayoutNotches(copy, BarMaximum);
            return copy;
        }

        static void LayoutNotches(BarCopy copy, float cap)
        {
            copy.NotchCap = cap;
            foreach (StatBarNotch notch in copy.Notches)
                if (notch != null) Object.Destroy(notch.gameObject);
            copy.Notches.Clear();

            StatBarNotch prefab = notchPrefabField == null ? null : notchPrefabField.GetValue(copy.Hunger) as StatBarNotch;
            if (prefab == null || cap <= 0f || copy.Reached == null || copy.Unreached == null) return;
            float angle = angleWidthField == null ? 90f : Convert.ToSingle(angleWidthField.GetValue(copy.Hunger));
            const float step = 10f;
            int count = Mathf.Clamp(Mathf.CeilToInt(cap / step) - 1, 0, 40);
            for (int i = 1; i <= count; i++)
            {
                float value = i * step;
                StatBarNotch notch = Object.Instantiate(prefab, copy.NotchParent);
                notch.name = "Hydrate or Dierate Thirst Notch";
                notch.transform.localPosition = Vector3.zero;
                notch.SetPosition(value / cap, angle, Mathf.Approximately(value % 50f, 0f));
                notch.SetMaterial(copy.Unreached);
                copy.Notches.Add(notch);
            }
        }

        static void UpdateNotches(BarCopy copy, float fraction, float cap, float alpha)
        {
            if (copy.Reached == null || copy.Unreached == null) return;
            if (!Mathf.Approximately(cap, copy.NotchCap)) LayoutNotches(copy, cap);
            copy.Reached.SetFloat("_AlphaLimit", alpha);
            copy.Unreached.SetFloat("_AlphaLimit", alpha);
            foreach (StatBarNotch notch in copy.Notches)
            {
                if (notch == null) continue;
                Material material = fraction >= notch.Position ? copy.Reached : copy.Unreached;
                if (notch.Renderer != null && notch.Renderer.sharedMaterial != material) notch.SetMaterial(material);
            }
        }

        static string PathFrom(Transform root, Transform target)
        {
            try
            {
                if (root == null || target == null) return null;
                if (target == root) return string.Empty;
                Il2CppSystem.Collections.Generic.List<string> parts = new Il2CppSystem.Collections.Generic.List<string>();
                while (target != null && target != root)
                {
                    parts.Insert(0, target.name + "#" + target.GetSiblingIndex());
                    target = target.parent;
                }
                return target == null ? null : string.Join("/", parts.ToArray());
            }
            catch (NullReferenceException)
            {
                return null;
            }
            catch (MissingReferenceException)
            {
                return null;
            }
        }

        static Transform Follow(Transform root, string path)
        {
            if (path == null) return null;
            if (path.Length == 0) return root;
            Transform current = root;
            foreach (string part in path.Split('/'))
            {
                int separator = part.LastIndexOf('#');
                int index;
                if (separator < 0 || !int.TryParse(part.Substring(separator + 1), out index) || index >= current.childCount) return null;
                current = current.GetChild(index);
            }
            return current;
        }

        static FieldInfo FindField(Type type, string name)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }

        static void ReportBarProblem(string message)
        {
            if (Time.time < nextBarDiagnosticAt) return;
            nextBarDiagnosticAt = Time.time + 30f;
            MelonLogger.Warning("Hydrate or Dierate: " + message + ".");
        }

        static void ReportBuildFailure(Exception exception)
        {
            if (Time.time < nextBuildFailureDiagnosticAt) return;
            nextBuildFailureDiagnosticAt = Time.time + 30f;
            MelonLogger.Warning("Hydrate or Dierate: hunger bar clone failed; skipping and retrying. " + exception);
        }

        static void RemoveBars()
        {
            foreach (BarCopy copy in bars)
            {
                if (copy.Bar != null) Object.Destroy(copy.Bar);
                foreach (Material material in copy.Owned)
                    if (material != null) Object.Destroy(material);
                if (copy.Reached != null) Object.Destroy(copy.Reached);
                if (copy.Unreached != null) Object.Destroy(copy.Unreached);
            }
            bars.Clear();
            barOwner = null;
        }
    }
}