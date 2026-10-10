using HarmonyLib;

namespace WolMultiplayer
{
    internal static class EntitySpawnHostHooks
    {
        [HarmonyPatch(typeof(Summoner.SummonerMinionState), "SummonEnemy")]
        internal static class SummonerMinionRelay
        {
            [HarmonyPostfix]
            static void Postfix(object __instance) => EntitySpawnSync.HostRelayMinion(__instance);
        }

        [HarmonyPatch(typeof(Summoner.SummonerSeekerState), "SummonEnemy")]
        internal static class SummonerSeekerRelay
        {
            [HarmonyPostfix]
            static void Postfix(object __instance) => EntitySpawnSync.HostRelaySeeker(__instance);
        }
    }
}
