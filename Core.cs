using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Alta;
using Alta.Console;
using Alta.Global;
using Alta.Liquid;
using Alta.Networking;
using Alta.Networking.Scripts.Player;
using Alta.Networking.Servers;
using Alta.Serialization;
using Alta.StatSystem;
using ATT.PlayerStates;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using Object = UnityEngine.Object;

[assembly: MelonInfo(typeof(Hydrateordierate.Mod), "Hydrate or Dierate", "0.0.1", "TheRavenSeb")]
[assembly: MelonGame("Alta", "A Township Tale")]

namespace Hydrateordierate
{
    public class Mod : MelonMod
    {
        static bool isServer;

        public override void OnInitializeMelon()
        {
            isServer = CommandLineArguments.Contains("/start_server");
            MelonLogger.Msg(isServer ? "Hydrate or Dierate: loaded on server." : "Hydrate or Dierate: loaded on client.");

            HarmonyLib.Harmony harmony = new HarmonyLib.Harmony("theravenseb.hydrateordierate");
            if (!isServer)
            {
                ClientSide.Initialize(harmony);
                return;
            }

            ServerSide.InitializeConfig();
            harmony.Patch(AccessTools.Method(typeof(PlayerDrinkingMouth), "LiquidAmountChanged"),
                prefix: new HarmonyMethod(typeof(ServerSide).GetMethod("BeforeDrink")));
            harmony.Patch(AccessTools.Method(typeof(PlayerDrinkingMouth), "Initialize"),
                postfix: new HarmonyMethod(typeof(ServerSide).GetMethod("AfterMouthReady")));
            MelonEvents.OnApplicationLateStart.Subscribe(RegisterCommands, 0, false);
        }

        static void RegisterCommands()
        {
            CommandService.CommandCollection.Collect(typeof(ThirstCommands).Assembly);
            MelonLogger.Msg("Hydrate or Dierate: thirst console commands registered.");
        }

        public override void OnUpdate()
        {
            ThirstStatSystem.Tick();
            if (isServer) ServerSide.Tick();
            else ClientSide.Tick();
        }
    }

    public static class HydrateApi
    {
        static readonly Dictionary<uint, float> thirstPerUnitByLiquidHash = new Dictionary<uint, float>();
        static readonly object gate = new object();

        public static bool RegisterLiquidThirst(uint liquidHash, float thirstPerUnit, string sourceModId = null, bool overwrite = true)
        {
            if (liquidHash == 0u) return false;
            if (thirstPerUnit < 0f) thirstPerUnit = 0f;

            lock (gate)
            {
                if (!overwrite && thirstPerUnitByLiquidHash.ContainsKey(liquidHash)) return false;
                thirstPerUnitByLiquidHash[liquidHash] = thirstPerUnit;
            }

            MelonLogger.Msg("Hydrate or Dierate: registered liquid " + liquidHash + " thirst/unit=" + thirstPerUnit.ToString("0.##") +
                (string.IsNullOrEmpty(sourceModId) ? string.Empty : " from " + sourceModId));
            return true;
        }

        public static bool RegisterLiquidThirst(LiquidDefinition liquid, float thirstPerUnit = 20f, string sourceModId = null, bool overwrite = true)
        {
            return liquid != null && RegisterLiquidThirst(liquid.Hash, thirstPerUnit, sourceModId, overwrite);
        }

        public static bool TryGetLiquidThirst(uint liquidHash, out float thirstPerUnit)
        {
            lock (gate)
            {
                return thirstPerUnitByLiquidHash.TryGetValue(liquidHash, out thirstPerUnit);
            }
        }

        public static bool TryGetLiquidThirst(LiquidDefinition liquid, out float thirstPerUnit)
        {
            if (liquid == null)
            {
                thirstPerUnit = 0f;
                return false;
            }

            return TryGetLiquidThirst(liquid.Hash, out thirstPerUnit);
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

            IDictionary items = itemsField.GetValue(null) as IDictionary;
            if (items == null || items.Count == 0) return false;
            IDictionary names = namesField.GetValue(null) as IDictionary;
            if (items.Contains(Hash) || (names != null && names.Contains(Name)))
                throw new InvalidOperationException("stat hash or name is already registered");
            foreach (DictionaryEntry entry in items)
            {
                StatDefinition existing = entry.Value as StatDefinition;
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

            List<StatManager> managers = FindPlayerManagers(prefabs);
            List<StatManager> populated = new List<StatManager>();
            List<string> emptyManagers = new List<string>();
            foreach (StatManager manager in managers)
            {
                List<StatDefinitionApplication> applications = manager.DefinitionApplications;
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
                List<StatDefinitionApplication> applications = manager.DefinitionApplications;
                foreach (StatDefinitionApplication application in applications)
                {
                    if (application == null)
                        throw new InvalidOperationException("a player StatManager prefab has an empty definition slot");
                    if (application.Definition == Definition)
                        throw new InvalidOperationException("a player StatManager prefab already contains the thirst stat");
                }
                int count = applications.Count;
                if (Alta.Serialization.Stream.CalculateRequiredBits((uint)count) !=
                    Alta.Serialization.Stream.CalculateRequiredBits((uint)(count + 1)))
                    throw new InvalidOperationException("a StatManager prefab has " + count +
                        " stats; adding thirst would widen the stat sync index");
                if (!counts.Contains(count)) counts.Add(count);
            }

            List<List<StatDefinitionApplication>> additions = new List<List<StatDefinitionApplication>>();
            foreach (StatManager manager in populated)
            {
                StatDefinitionApplication application = new StatDefinitionApplication(Definition, Maximum);
                application.Name = Name;
                SetNumericMember(application, "defaultMinimumValue", 0f);
                SetNumericMember(application, "defaultMaximumValue", Maximum);
                additions.Add(new List<StatDefinitionApplication> { application });
            }
            for (int i = 0; i < populated.Count; i++)
                populated[i].DefinitionApplications.AddRange(additions[i]);

            prefabsDone = true;
            counts.Sort();
            List<string> countNames = new List<string>();
            foreach (int count in counts) countNames.Add(count.ToString());
            MelonLogger.Msg("Hydrate or Dierate: added thirst to " + populated.Count +
                " player StatManager prefab(s); vanilla counts " + string.Join("/", countNames.ToArray()) +
                (emptyManagers.Count == 0 ? "." : "; left " + emptyManagers.Count + " zero-stat manager(s) unchanged."));
            return true;
        }

        static List<StatManager> FindPlayerManagers(PlayerControllerPrefabs prefabs)
        {
            List<StatManager> managers = new List<StatManager>();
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

    public static class ServerSide
    {
        public const int ModMessageType = 40;
        const uint ClientHello = 0u;
        static ISocket socket;
        static readonly object connectionStateLock = new object();
        static readonly Dictionary<Connection, float> lastHurt = new Dictionary<Connection, float>();
        static readonly HashSet<Connection> moddedConnections = new HashSet<Connection>();
        static readonly HashSet<Connection> disabledLogged = new HashSet<Connection>();
        static float lastTick;
        static float nextConfigReloadAt;
        static float nextConfigErrorLogAt;
        static LiquidData water;
        static float waterThirstPerUnit = 40f;
        static string configPath;
        public static float DrainSeconds = 5400f;

        public static void InitializeConfig()
        {
            configPath = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory,
                "Hydrateordierate", "config.txt");
            if (!File.Exists(configPath))
            {
                LoadLegacyWaterThirst();
                string error;
                if (!TrySaveConfig(DrainSeconds, waterThirstPerUnit, out error))
                {
                    MelonLogger.Error("Hydrate or Dierate: could not create config at " + configPath + ": " + error);
                    return;
                }
                MelonLogger.Msg("Hydrate or Dierate: created config at " + configPath + ".");
            }

            string reloadError;
            if (!ReloadConfig(out reloadError))
                MelonLogger.Error("Hydrate or Dierate: could not load config at " + configPath + ": " + reloadError);
        }

        static void LoadLegacyWaterThirst()
        {
            string legacyPath = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory,
                "Hydrateordierate", "water-thirst.txt");
            if (!File.Exists(legacyPath)) return;

            try
            {
                float value;
                if (float.TryParse(File.ReadAllText(legacyPath).Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value) && IsValidWaterThirst(value))
                {
                    waterThirstPerUnit = value;
                    MelonLogger.Msg("Hydrate or Dierate: migrated the existing water thirst setting into config.txt.");
                }
                else
                {
                    MelonLogger.Warning("Hydrate or Dierate: ignored invalid legacy water thirst setting at " + legacyPath + ".");
                }
            }
            catch (IOException exception)
            {
                MelonLogger.Error("Hydrate or Dierate: could not read legacy water thirst setting at " + legacyPath + ": " + exception.Message);
            }
            catch (UnauthorizedAccessException exception)
            {
                MelonLogger.Error("Hydrate or Dierate: could not read legacy water thirst setting at " + legacyPath + ": " + exception.Message);
            }
        }

        public static bool ReloadConfig(out string error)
        {
            return ReloadConfig(out error, true);
        }

        static bool ReloadConfig(out string error, bool logSuccess)
        {
            if (string.IsNullOrEmpty(configPath))
            {
                error = "server config storage has not initialized";
                return false;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(configPath);
            }
            catch (IOException exception)
            {
                error = exception.Message;
                return false;
            }
            catch (UnauthorizedAccessException exception)
            {
                error = exception.Message;
                return false;
            }

            float drainMinutes = 0f;
            float waterValue = 0f;
            bool hasDrain = false;
            bool hasWater = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                int separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    error = "invalid setting on line " + (i + 1);
                    return false;
                }

                string key = line.Substring(0, separator).Trim();
                string text = line.Substring(separator + 1).Trim();
                float value;
                if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                    float.IsNaN(value) || float.IsInfinity(value))
                {
                    error = "invalid number for '" + key + "' on line " + (i + 1);
                    return false;
                }

                if (string.Equals(key, "drainMinutes", StringComparison.OrdinalIgnoreCase))
                {
                    if (hasDrain)
                    {
                        error = "duplicate drainMinutes setting";
                        return false;
                    }
                    drainMinutes = value;
                    hasDrain = true;
                }
                else if (string.Equals(key, "waterThirstPerUnit", StringComparison.OrdinalIgnoreCase))
                {
                    if (hasWater)
                    {
                        error = "duplicate waterThirstPerUnit setting";
                        return false;
                    }
                    waterValue = value;
                    hasWater = true;
                }
                else
                {
                    error = "unknown setting '" + key + "' on line " + (i + 1);
                    return false;
                }
            }

            if (!hasDrain || !hasWater)
            {
                error = "config must include drainMinutes and waterThirstPerUnit";
                return false;
            }
            if (!IsValidDrainMinutes(drainMinutes))
            {
                error = "drainMinutes must be at least 0.1";
                return false;
            }
            if (!IsValidWaterThirst(waterValue))
            {
                error = "waterThirstPerUnit must be between 0 and 100";
                return false;
            }

            DrainSeconds = drainMinutes * 60f;
            waterThirstPerUnit = waterValue;
            error = null;
            if (logSuccess)
                MelonLogger.Msg("Hydrate or Dierate: config reloaded (drain " + drainMinutes.ToString("0.##", CultureInfo.InvariantCulture) + " min, water " + waterValue.ToString("0.##", CultureInfo.InvariantCulture) + " thirst/unit).");
            return true;
        }

        static bool TrySaveConfig(float drainSeconds, float waterValue, out string error)
        {
            string temporaryPath = configPath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                string contents = "# Hydrate or Dierate server settings" + Environment.NewLine +
                    "# Minutes for thirst to drain from 100 to 0" + Environment.NewLine +
                    "drainMinutes=" + (drainSeconds / 60f).ToString("0.##", CultureInfo.InvariantCulture) + Environment.NewLine +
                    "# Thirst restored by each unit of water" + Environment.NewLine +
                    "waterThirstPerUnit=" + waterValue.ToString("0.##", CultureInfo.InvariantCulture) + Environment.NewLine;
                File.WriteAllText(temporaryPath, contents);
                if (File.Exists(configPath)) File.Replace(temporaryPath, configPath, null);
                else File.Move(temporaryPath, configPath);
                error = null;
                return true;
            }
            catch (IOException exception)
            {
                error = exception.Message;
                return false;
            }
            catch (UnauthorizedAccessException exception)
            {
                error = exception.Message;
                return false;
            }
        }

        static bool IsValidDrainMinutes(float minutes)
        {
            return !float.IsNaN(minutes) && !float.IsInfinity(minutes) && minutes >= 0.1f && minutes <= float.MaxValue / 60f;
        }

        static bool IsValidWaterThirst(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f && value <= 100f;
        }

        public static bool SetDrainMinutes(float minutes, out string error)
        {
            if (!IsValidDrainMinutes(minutes))
            {
                error = "drain time must be at least 0.1 minutes";
                return false;
            }
            if (string.IsNullOrEmpty(configPath))
            {
                error = "server config storage has not initialized";
                return false;
            }
            float seconds = minutes * 60f;
            if (!TrySaveConfig(seconds, waterThirstPerUnit, out error)) return false;
            DrainSeconds = seconds;
            return true;
        }

        public static bool SetWaterThirst(float value, out string error)
        {
            if (!IsValidWaterThirst(value))
            {
                error = "water thirst must be between 0 and 100";
                return false;
            }
            if (string.IsNullOrEmpty(configPath))
            {
                error = "server config storage has not initialized";
                return false;
            }
            if (!TrySaveConfig(DrainSeconds, value, out error)) return false;
            waterThirstPerUnit = value;
            return true;
        }

        public static float WaterThirstPerUnit
        {
            get { return waterThirstPerUnit; }
        }

        public static void Tick()
        {
            if (socket == null)
            {
                ISocket current = Socket.Current;
                if (current == null || !current.IsServer || current.TransportSocket == null) return;
                socket = current;
                current.ConnectionCreated += TrackConnection;
                foreach (Connection connection in current.Connections) TrackConnection(connection);
            }

            if (nextConfigReloadAt <= 0f)
                nextConfigReloadAt = Time.time + 10f;
            else if (Time.time >= nextConfigReloadAt)
            {
                nextConfigReloadAt = Time.time + 10f;
                string error;
                if (!ReloadConfig(out error, false))
                {
                    if (Time.time >= nextConfigErrorLogAt)
                    {
                        nextConfigErrorLogAt = Time.time + 30f;
                        MelonLogger.Error("Hydrate or Dierate: automatic config reload failed: " + error);
                    }
                }
                else
                {
                    nextConfigErrorLogAt = 0f;
                }
            }

            float elapsed = Time.time - lastTick;
            if (lastTick <= 0f)
            {
                lastTick = Time.time;
                return;
            }
            if (elapsed < 1f) return;
            float dt = Mathf.Min(elapsed, 2f);
            lastTick = Time.time;

            foreach (Connection connection in socket.Connections)
            {
                Player player = connection.Player as Player;
                if (player == null) continue;
                if (!IsConnectionThirstEnabled(connection))
                {
                    bool firstNotice;
                    lock (connectionStateLock) firstNotice = disabledLogged.Add(connection);
                    if (firstNotice)
                        MelonLogger.Msg("Hydrate or Dierate: thirst disabled for " + NameOf(player) + " (client mod not detected).");
                    continue;
                }

                Stat stat = GetThirstStat(player);
                if (stat == null) continue;

                float next = Mathf.Max(0f, stat.Base - dt * 100f / DrainSeconds);
                if (next != stat.Base) SetStatValue(stat, next);
                if (next <= 0f)
                {
                    bool shouldHurt;
                    lock (connectionStateLock)
                    {
                        float last;
                        shouldHurt = !lastHurt.TryGetValue(connection, out last) || Time.time - last >= 15f;
                        if (shouldHurt) lastHurt[connection] = Time.time;
                    }
                    if (shouldHurt) Hurt(player);
                }
            }
        }

        static void TrackConnection(Connection connection)
        {
            connection.SetHandler((MessageType)ModMessageType, ReceiveClientMessage);
            connection.Disconnected -= Forget;
            connection.Disconnected += Forget;
        }

        static void ReceiveClientMessage(Connection connection, Alta.Serialization.Stream stream)
        {
            uint kind = uint.MaxValue;
            stream.SerializeBits(ref kind, 8);
            if (kind != ClientHello) return;

            bool newlyEnabled;
            lock (connectionStateLock)
            {
                newlyEnabled = moddedConnections.Add(connection);
                if (newlyEnabled) disabledLogged.Remove(connection);
            }
            if (newlyEnabled) MelonLogger.Msg("Hydrate or Dierate: thirst enabled for a client with the mod.");
        }

        static void Forget(Connection connection)
        {
            lock (connectionStateLock)
            {
                lastHurt.Remove(connection);
                moddedConnections.Remove(connection);
                disabledLogged.Remove(connection);
            }
        }

        static bool IsConnectionThirstEnabled(Connection connection)
        {
            lock (connectionStateLock) return moddedConnections.Contains(connection);
        }

        static bool IsThirstEnabled(Player player)
        {
            if (player == null || socket == null) return false;
            foreach (Connection connection in socket.Connections)
                if (connection.Player == player) return IsConnectionThirstEnabled(connection);
            return false;
        }

        static Stat GetThirstStat(Player player)
        {
            if (player == null || player.PlayerController == null || player.PlayerController.Health == null ||
                player.PlayerController.Health.StatManager == null) return null;
            Stat stat;
            return player.PlayerController.Health.StatManager.GetStat(ThirstStatSystem.Name, out stat) ? stat : null;
        }

        static void SetStatValue(Stat stat, float value)
        {
            float next = Mathf.Clamp(value, 0f, 100f);
            stat.ChangeData = next - stat.Base;
            stat.Base = next;
            stat.ForceServerUpdate();
        }

        static void Hurt(Player player)
        {
            Stat health;
            if (!player.PlayerController.Health.StatManager.GetStat("health", out health)) return;
            const float step = 0.1f;
            const float floor = 0.2f;
            if (health.Base <= floor) return;
            float next = Mathf.Max(health.Base - step, floor);
            health.ChangeData = next - health.Base;
            health.Base = next;
            health.ForceServerUpdate();
            MelonLogger.Msg("Hydrate or Dierate: " + NameOf(player) + " is dehydrated, health " + next.ToString("0.00"));
        }

        public static void BeforeDrink(PlayerDrinkingMouth __instance, ILiquidContainer container, int oldLevel, int newLevel)
        {
            if (newLevel <= oldLevel || container.ContainedLiquid == null) return;
            ConsumptionManager cm = Traverse.Create(__instance).Field("consumer").GetValue<ConsumptionManager>();
            if (cm == null || cm.Player == null) return;
            Player player = cm.Player.NetworkPlayer;
            if (!IsThirstEnabled(player)) return;
            Stat stat = GetThirstStat(player);
            if (stat == null) return;

            float gain = PerUnit(container.ContainedLiquid) * (newLevel - oldLevel);
            SetStatValue(stat, stat.Base + gain);
        }

        static float PerUnit(LiquidContent c)
        {
            if (c.Liquid != null && c.Liquid.Hash == 44872u) return waterThirstPerUnit;

            float custom;
            if (c.Liquid != null && HydrateApi.TryGetLiquidThirst(c.Liquid.Hash, out custom))
                return custom;

            if (c.Liquid == null)
                return c.Data != null && c.Data.ChunkVisuals.Any() ? 25f : 10f;

            return 10f;
        }

        public static void AfterMouthReady(PlayerDrinkingMouth __instance)
        {
            ILiquidContainer mouth = __instance.GetComponent<ILiquidContainer>();
            if (mouth == null) return;
            mouth.AddFilter += delegate (LiquidData data, ref bool result)
            {
                if (water == null) water = HashedGeneralValue<LiquidDefinition>.Get(44872u).Data;
                if (!result || data == null || data != water) return;
                Player player = PlayerOf(__instance);
                if (player != null && ThirstOf(player) >= 100f) result = false;
            };
        }

        static Player PlayerOf(PlayerDrinkingMouth mouth)
        {
            ConsumptionManager cm = Traverse.Create(mouth).Field("consumer").GetValue<ConsumptionManager>();
            return cm == null || cm.Player == null ? null : cm.Player.NetworkPlayer;
        }

        static float ThirstOf(Player player)
        {
            if (!IsThirstEnabled(player)) return 0f;
            Stat stat = GetThirstStat(player);
            return stat == null ? 0f : stat.Base;
        }

        public static bool SetThirst(IPlayer player, float value)
        {
            Player target = player as Player;
            if (!IsThirstEnabled(target)) return false;
            Stat stat = GetThirstStat(target);
            if (stat == null) return false;
            SetStatValue(stat, value);
            return true;
        }

        public static bool TryGetThirst(IPlayer player, out float value)
        {
            Player target = player as Player;
            Stat stat = IsThirstEnabled(target) ? GetThirstStat(target) : null;
            if (stat != null)
            {
                value = stat.Base;
                return true;
            }
            value = 0f;
            return false;
        }

        public static string NameOf(Player player)
        {
            return player == null || player.UserInfo == null ? "(unknown)" : player.UserInfo.Username;
        }

        public static List<string> ListThirst()
        {
            List<string> lines = new List<string>();
            if (socket == null) return lines;
            foreach (Connection connection in socket.Connections)
            {
                Player player = connection.Player as Player;
                float value;
                if (player != null && TryGetThirst(player, out value))
                    lines.Add(NameOf(player) + ": " + value.ToString("0.0"));
            }
            return lines;
        }
    }

    [Module("thirst", "Hydrate or Dierate test tools")]
    public static class ThirstCommands
    {
        [Command("set", "Set thirst 0 to 100, e.g. thirst set Bob 10")]
        public static string Set(PlayerList players, float value)
        {
            int n = 0;
            foreach (IPlayer p in players) if (ServerSide.SetThirst(p, value)) n++;
            return "thirst " + Mathf.Clamp(value, 0f, 100f) + " for " + n + " player(s)";
        }

        [Command("get", "Show one player's thirst")]
        public static string Get(Player player)
        {
            float value;
            if (!ServerSide.TryGetThirst(player, out value)) return ServerSide.NameOf(player) + " has thirst disabled (client mod not detected)";
            return ServerSide.NameOf(player) + ": " + value.ToString("0.0");
        }

        [Command("list", "Show every tracked player's thirst")]
        public static string List()
        {
            List<string> lines = ServerSide.ListThirst();
            return lines.Count == 0 ? "no players with thirst enabled" : string.Join("\n", lines.ToArray());
        }

        [Command("drain", "Set and save minutes for a full bar to empty")]
        public static string Drain(float minutes)
        {
            if (float.IsNaN(minutes) || float.IsInfinity(minutes) || minutes < 0.1f)
                return "drain time must be at least 0.1 minutes";

            string error;
            if (!ServerSide.SetDrainMinutes(minutes, out error))
            {
                MelonLogger.Error("Hydrate or Dierate: failed to save drain setting: " + error);
                return "could not save the drain setting: " + error;
            }
            return "a full bar now empties in " + minutes.ToString("0.##", CultureInfo.InvariantCulture) + " min; saved to config.txt";
        }

        [WithPermissionOnly("server_owner")]
        [Command("reload", "Reload drain and water settings from config.txt")]
        public static string Reload()
        {
            if (!IsServerOwner()) return "only the server owner can reload the thirst config";
            string error;
            if (!ServerSide.ReloadConfig(out error))
            {
                MelonLogger.Error("Hydrate or Dierate: failed to reload config: " + error);
                return "could not reload the thirst config: " + error;
            }
            return "thirst config reloaded";
        }

        [WithPermissionOnly("server_owner")]
        [Command("water", "Set thirst restored by each unit of water (0 to 100)")]
        public static string Water(float amount)
        {
            if (!IsServerOwner()) return "only the server owner can change water thirst";
            if (float.IsNaN(amount) || float.IsInfinity(amount) || amount < 0f || amount > 100f)
                return "water thirst must be between 0 and 100";

            string error;
            if (!ServerSide.SetWaterThirst(amount, out error))
            {
                MelonLogger.Error("Hydrate or Dierate: failed to save water thirst setting: " + error);
                return "could not save the water thirst setting: " + error;
            }
            return "water now restores " + amount.ToString("0.##", CultureInfo.InvariantCulture) + " thirst per unit; saved to UserData/Hydrateordierate/config.txt";
        }

        [Command("water-get", "Show thirst restored by each unit of water")]
        public static string WaterGet()
        {
            return "water restores " + ServerSide.WaterThirstPerUnit.ToString("0.##", CultureInfo.InvariantCulture) + " thirst per unit";
        }

        static bool IsServerOwner()
        {
            CommandContext context = CommandService.CurrentContext;
            return context != null && context.CallingUser != null && context.CallingUser.Policies != null &&
                context.CallingUser.Policies.Any(policy => string.Equals(policy, "server_owner", StringComparison.OrdinalIgnoreCase));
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
        static float nextScan;
        static float nextBarDiagnosticAt;
        static float nextBuildFailureDiagnosticAt;
        static float nextStatDiagnosticAt;
        static PlayerController barOwner;
        static Connection serverConnection;
        static int helloAttempts;
        static float nextHelloAt;

        public static void Initialize(HarmonyLib.Harmony harmony)
        {
            MethodInfo connectionApproved = AccessTools.Method(typeof(JoinServerPipeline), "ConnectionApprovedByServer", new Type[] { typeof(Connection) });
            if (connectionApproved == null)
            {
                MelonLogger.Error("Hydrate or Dierate: cannot detect modded clients because ConnectionApprovedByServer was not found.");
                return;
            }

            harmony.Patch(connectionApproved, postfix: new HarmonyMethod(typeof(ClientSide).GetMethod("OnConnectionApproved", BindingFlags.Public | BindingFlags.Static)));
        }

        public static void OnConnectionApproved(Connection connection)
        {
            serverConnection = connection;
            helloAttempts = 0;
            nextHelloAt = 0f;
        }

        static void SendClientHello()
        {
            if (serverConnection == null || !serverConnection.IsApproved || PlayerController.Current == null ||
                helloAttempts >= 5 || Time.time < nextHelloAt) return;

            nextHelloAt = Time.time + 3f;
            helloAttempts++;

            NetworkingSettings settings = GlobalSettings<NetworkingSettings>.Instance;
            var channel = settings == null ? null : settings.Channels
                .Where(candidate => candidate.IsReliable)
                .OrderBy(candidate => candidate.MaximumSendInterval)
                .FirstOrDefault();
            if (channel == null)
            {
                MelonLogger.Error("Hydrate or Dierate: cannot identify this client to the server because no reliable network channel is available.");
                helloAttempts = 5;
                return;
            }

            bool sent = serverConnection.Send(channel, (MessageType)ServerSide.ModMessageType,
                delegate (Connection connection, Alta.Serialization.Stream stream)
                {
                    uint kind = 0u;
                    stream.SerializeBits(ref kind, 8);
                });
            if (!sent) MelonLogger.Warning("Hydrate or Dierate: the client hello could not be sent; will retry if attempts remain.");
        }

        public static void Tick()
        {
            SendClientHello();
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
            Renderer[] corners = cornersField == null ? null : cornersField.GetValue(source) as Renderer[];
            if (corners != null)
                foreach (Renderer renderer in corners)
                {
                    string path = renderer == null ? null : PathFrom(sourceRoot, renderer.transform);
                    if (!string.IsNullOrEmpty(path)) keepPaths.Add(path);
                }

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

            if (source.ReachedMaterial != null) copy.Reached = new Material(source.ReachedMaterial);
            if (source.UnreachedMaterial != null) copy.Unreached = new Material(source.UnreachedMaterial);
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
                List<string> parts = new List<string>();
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