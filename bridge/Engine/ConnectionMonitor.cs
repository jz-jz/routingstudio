namespace RoutingStudio;

internal sealed record RuntimeLog(string time, string level, string source, string message);

internal sealed record ActiveConnection(string id, string process, string network, string target,
    string outlet, string matchedRule, long upload, long download, string startedAt);
