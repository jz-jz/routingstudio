namespace RoutingStudio;

internal sealed partial class DesktopWorkspace
{
    private string coreAssemblyPath;
    internal string ActiveCoreVersion => engine?.CoreVersion;

    internal void UseCoreAssembly(string path) => coreAssemblyPath = path;

    internal async Task<Action> PrepareCoreUpdateAsync(string path, CancellationToken cancellation)
    {
        var current = engine;
        if (current == null)
        {
            // 即使尚未连接，也要真正加载并校验候选代码及 ABI。
            var endpoints = settings.GetEndpoints(Rules.ToArray());
            var profile = Profile ?? RoutingStudio.Profile.ForUniVpn([]);
            string configuration = await profile.RuntimeConfigAsync(Rules.ToArray(), endpoints, cancellation,
                settings.PolicyChoices(profile.ContentFingerprint), settings.EnableIpv6, DisabledImportedRules);
            await Task.Run(() => HotCorePlan.Parse(configuration, endpoints, path), cancellation);
            return () =>
            {
                if (engine != null || Busy) throw new InvalidOperationException("代理状态已变化，请重新应用更新。");
                coreAssemblyPath = path;
            };
        }
        var candidate = await current.PrepareCoreAsync(path, cancellation);
        return () =>
        {
            if (engine != current || Busy) throw new InvalidOperationException("代理状态已变化，请重新应用更新。");
            candidate.Commit(current);
            coreAssemblyPath = path;
        };
    }
}
