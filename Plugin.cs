using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace SolarExpanse.ColonistMigration
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "jason.solarexpanse.colonistmigration";
        public const string PluginName = "Colonist Migration";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Log;

        private void Awake()
        {
            Log = Logger;
            try
            {
                var harmony = new Harmony(PluginGuid);
                ColonistTransport.Apply(harmony);
                Log.LogInfo(PluginName + " " + PluginVersion + " loaded; colonist transport patches applied.");
            }
            catch (Exception e)
            {
                Log.LogError("Failed to initialize colonist transport: " + e);
            }
        }
    }
}
