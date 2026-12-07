namespace RoutingStudio;

internal sealed record RuntimeLog(string time, string level, string source, string message,
    string host = null, int port = 0, string process = null);

internal sealed record ActiveConnection(string id, string process, string network, string target,
    string outlet, string matchedRule, long upload, long download, string startedAt, string host = null, int port = 0);
