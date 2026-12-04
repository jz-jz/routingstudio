using System.Text;
using RoutingStudio;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

internal sealed record DetectedClashProfile(string Uid, Profile Profile, bool Generated, string SubscriptionName);

internal static class ClashVergeDiscovery
{
    private const string DirectoryName = "io.github.clash-verge-rev.clash-verge-rev";

    internal static DetectedClashProfile Find(string workspaceId)
    {
        string roaming = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrEmpty(roaming) || !Path.IsPathFullyQualified(roaming))
            return null;

        try
        {
            string home = Path.Combine(roaming, DirectoryName);
            if (!OrdinaryDirectory(home))
                return null;
            string indexPath = Path.Combine(home, "profiles.yaml");
            if (!OrdinaryFile(indexPath) || new FileInfo(indexPath).Length > 1024 * 1024)
                return null;
            var index = new YamlStream();
            using (var reader = new StreamReader(indexPath, new UTF8Encoding(false, true)))
                index.Load(reader);
            if (index.Documents.Count != 1 || index.Documents[0].RootNode is not YamlMappingNode root ||
                Scalar(root, "current") is not { Length: > 0 } uid ||
                !root.Children.TryGetValue(new YamlScalarNode("items"), out var items) ||
                items is not YamlSequenceNode profiles)
                return null;
            var selected = profiles.OfType<YamlMappingNode>().FirstOrDefault(item =>
                Scalar(item, "uid") == uid && Scalar(item, "type") is "local" or "remote");
            if (selected == null)
                return null;

            string subscriptionName = Scalar(selected, "type") == "remote"
                ? Profile.DisplayName(Scalar(selected, "name"), "Clash Verge Rev 远程订阅")
                : null;

            if (ReadCandidate(Path.Combine(home, "clash-verge.yaml"), workspaceId) is { } merged)
                return new(uid, merged, true, subscriptionName);

            string directory = Path.Combine(home, "profiles");
            string file = Scalar(selected, "file");
            if (string.IsNullOrEmpty(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Path.GetExtension(file).ToLowerInvariant() is not (".yaml" or ".yml") ||
                !OrdinaryDirectory(directory))
                return null;
            return ReadCandidate(Path.Combine(directory, file), workspaceId) is { } original
                ? new(uid, original, false, subscriptionName)
                : null;
        }
        catch (Exception error) when (Unreadable(error))
        {
            return null;
        }
    }

    private static Profile ReadCandidate(string path, string workspaceId)
    {
        if (!OrdinaryFile(path))
            return null;
        try
        {
            var profile = new Profile(path, workspaceId);
            return profile.RuleCount > 0 || profile.Policies.Length > 2 ? profile : null;
        }
        catch (Exception error) when (Unreadable(error))
        {
            return null;
        }
    }

    private static bool OrdinaryDirectory(string path) => Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool OrdinaryFile(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool Unreadable(Exception error) =>
        error is IOException or UnauthorizedAccessException or YamlException or DecoderFallbackException
            or InvalidDataException;

    private static string Scalar(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode scalar
            ? scalar.Value
            : null;
}
