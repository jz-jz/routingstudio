part of 'studio.dart';

const _exitCheckDisclosure =
    '检测依次尝试 api.ipify.org、Cloudflare trace、Amazon checkip 的 HTTPS 服务；'
    '实际使用的服务会看到对应请求的公网 IP，结果会注明来源。';

class _LocalNetworkPanel extends StatelessWidget {
  const _LocalNetworkPanel({required this.data, required this.onCheck});
  final Json? data;
  final VoidCallback? onCheck;

  @override
  Widget build(BuildContext context) {
    final addresses = (data?['localAddresses'] as List? ?? const [])
        .cast<Json>();
    return _Panel(
      padding: const EdgeInsets.all(16),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          const Text('本机网络', style: TextStyle(fontWeight: FontWeight.w700)),
          const SizedBox(height: 8),
          if (addresses.isEmpty)
            Text(data?['issue'] as String? ?? '尚未取得活动网络接口地址，可点击重新检测。')
          else
            for (final address in addresses)
              SelectableText('${address['name']}：${address['address']}'),
          const SizedBox(height: 6),
          const Text(
            '以上是本机网络接口地址。公网出口通过下方检测单独查询，不要求先启动代理。',
            style: TextStyle(color: gray, fontSize: 12),
          ),
          const SizedBox(height: 8),
          Align(
            alignment: Alignment.centerLeft,
            child: OutlinedButton.icon(
              key: const ValueKey('check-local-network'),
              onPressed: onCheck,
              icon: const Icon(Icons.network_check_rounded, size: 18),
              label: const Text('检测本机网络与公网 IP'),
            ),
          ),
        ],
      ),
    );
  }
}

String _matchedRuleLabel(String? rule, {String missing = '旧记录未提供匹配信息'}) {
  if (rule == null || rule.isEmpty) return missing;
  final domain = RegExp(r'^DomainSuffix\((.*)\)$').firstMatch(rule);
  if (domain != null) return '域名后缀 · ${domain.group(1)}';
  final application = RegExp(r'ProcessName[,(]([^)]+)').firstMatch(rule);
  if (application != null) return '应用规则 · ${application.group(1)}';
  if (rule == 'Match') return '默认规则';
  return rule;
}

class _RoutingFeedback extends StatelessWidget {
  const _RoutingFeedback({
    required this.data,
    required this.onConnections,
    required this.onAddresses,
    required this.copy,
  });
  final Json data;
  final VoidCallback onConnections;
  final VoidCallback onAddresses;
  final Future<void> Function(String) copy;

  @override
  Widget build(BuildContext context) {
    final running = data['running'] == true;
    final capture = data['capture'] as Json?;
    final systemMode = capture?['mode'] != 'manual';
    final systemActive = capture?['active'] == true;
    final records = (data['records'] as List? ?? const []).cast<Json>();
    final verified = records
        .where(
          (record) => (record['matchedRule'] as String?)?.isNotEmpty == true,
        )
        .toList();
    final forwarded = verified.where((record) => record['problem'] == null);
    final rejected = verified
        .where((record) => record['problem'] == '规则拒绝连接')
        .length;
    final blocked = data['rulesRestoreIssue'] != null;
    final recoveryIssue = data['recoveryIssue'] as String?;
    final title = recoveryIssue != null
        ? '网络恢复待确认'
        : blocked
        ? '先恢复已保存的规则'
        : !running
        ? data['profile'] == null
              ? '先导入配置，再选择应用或网站'
              : data['dirty'] == true
              ? '规则有修改，点击「保存并启动」'
              : '规则已准备，点击「启动代理」'
        : verified.isEmpty
        ? '代理已启动，等待应用流量'
        : forwarded.isEmpty
        ? rejected == verified.length
              ? '已命中拒绝规则'
              : '已命中规则，出口连接失败'
        : '已观察到规则命中';
    final description =
        recoveryIssue ??
        (blocked
            ? '规则文件未能恢复，代理暂时不能启动。点击「重新打开规则」选择正确的规则文件。'
            : !running
            ? systemMode
                  ? '选择应用或添加网站 → 启动系统分流 → 在目标应用访问 → 查看命中记录。'
                  : '选择应用或添加网站 → 启动代理 → 在应用中填入代理地址 → 访问后查看命中记录。'
            : verified.isEmpty
            ? systemMode
                  ? systemActive
                        ? '请在目标应用重新发起连接，再查看实际应用、出口和命中规则。'
                        : '系统流量接入尚未确认，请在「配置」查看状态，或在「连接」查看运行日志。'
                  : '先把本地代理地址填入目标应用，再访问网站。默认浏览器不会自动接入。'
            : '本次会话 ${verified.length} 条匹配 · ${forwarded.length} 条已转发 · $rejected 条规则拒绝。'
                  '走 DIRECT（直连）时，即使已转发也可能显示本机 IP。');
    final addresses = (data['addresses'] as List? ?? const []).cast<Json>();
    final defaultAddress = addresses
        .where((address) => address['key'] == null)
        .firstOrNull;
    final activePort = defaultAddress?['activePort'] as int?;
    return _Panel(
      padding: const EdgeInsets.all(16),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Icon(
                running && forwarded.isNotEmpty
                    ? Icons.verified_outlined
                    : Icons.route_outlined,
                color: running && forwarded.isNotEmpty ? green : accent,
              ),
              const SizedBox(width: 10),
              Expanded(
                child: Text(
                  title,
                  style: const TextStyle(fontWeight: FontWeight.w700),
                ),
              ),
            ],
          ),
          const SizedBox(height: 8),
          Text(description, style: const TextStyle(color: gray)),
          if (running) ...[
            const SizedBox(height: 10),
            Wrap(
              spacing: 8,
              runSpacing: 4,
              children: [
                if (!systemMode && activePort != null && activePort != 0)
                  OutlinedButton.icon(
                    onPressed: () => copy('127.0.0.1:$activePort'),
                    icon: const Icon(Icons.copy_rounded, size: 16),
                    label: const Text('复制默认代理地址'),
                  ),
                TextButton(
                  onPressed: onAddresses,
                  child: const Text('查看代理地址和出口 IP'),
                ),
                FilledButton.tonal(
                  onPressed: onConnections,
                  child: const Text('检查规则生效'),
                ),
              ],
            ),
          ],
        ],
      ),
    );
  }
}

class _ExitCheckResult extends StatelessWidget {
  const _ExitCheckResult(this.result);
  final Json result;

  @override
  Widget build(BuildContext context) {
    final proxyIp = result['proxyIp'] as String?;
    final localIp = result['localIp'] as String?;
    return _Panel(
      padding: const EdgeInsets.all(16),
      child: Semantics(
        liveRegion: true,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(
              '最近检测 · ${result['entry']}',
              style: const TextStyle(fontWeight: FontWeight.w700),
            ),
            const SizedBox(height: 6),
            if (result['entry'] != '本机网络')
              Text('所选入口的出口 IP：${proxyIp ?? '未取得'}'),
            Tooltip(
              message: '不使用本应用 HTTP 代理时查询到的公网出口；与局域网地址不同。',
              child: Text('本机公网 IP：${localIp ?? '未取得'}'),
            ),
            if (result['proxySource'] case final String source)
              Text(
                '入口检测来源：$source',
                style: const TextStyle(color: gray, fontSize: 12),
              ),
            if (result['localSource'] case final String source)
              Text(
                '本机检测来源：$source',
                style: const TextStyle(color: gray, fontSize: 12),
              ),
            if (result['error'] case final String error) ...[
              const SizedBox(height: 6),
              _Notice(error, warning: true),
            ] else if (proxyIp != null && localIp != null)
              Text(
                proxyIp == localIp ? '入口 IP 与本机 IP 相同。' : '入口 IP 与本机 IP 不同。',
              ),
            const SizedBox(height: 4),
            Text(
              '检测时间：${result['checkedAt']}',
              style: const TextStyle(color: gray, fontSize: 12),
            ),
          ],
        ),
      ),
    );
  }
}
