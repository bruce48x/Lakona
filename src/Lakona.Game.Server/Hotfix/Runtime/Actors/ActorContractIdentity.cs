namespace Lakona.Game.Server.Hotfix;

// Shared by the generator and host for validating contract IDs.
internal static class ActorContractIdentity
{
    internal static string Key(string actor, string method, string request, string result) =>
        $"actor:{actor}|method:{method}|request:{request}|result:{result}";

    internal static ulong Id(string key)
    {
        unchecked
        {
            var hash = 14695981039346656037UL;
            foreach (var value in System.Text.Encoding.UTF8.GetBytes(key))
                hash = (hash ^ value) * 1099511628211UL;
            return hash;
        }
    }
}
