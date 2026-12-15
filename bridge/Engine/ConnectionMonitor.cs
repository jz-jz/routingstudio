namespace RoutingStudio;

internal sealed record RuntimeLog(string time, string level, string source, string message,
    string host = null, int port = 0, string process = null, string originalAddress = null, string application = null);

internal sealed record ActiveConnection(string id, string process, string network, string target,
    string outlet, string matchedRule, long upload, long download, string startedAt, string host = null, int port = 0,
    string originalAddress = null, string application = null, string[] processAncestors = null)
{
    internal long StartOrder { get; init; }
}
