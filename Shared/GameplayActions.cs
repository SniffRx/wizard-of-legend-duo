namespace WolMultiplayer.Network
{
    internal static class GameplayActions
    {
        internal static readonly string[] Names = { "Skill0", "Skill1", "Skill2", "Skill3", "Skill4", "Skill5", "Interact", "Confirm" };
        internal static bool Contains(string action)
        {
            foreach (string name in Names) if (name == action) return true;
            return false;
        }
    }
}
