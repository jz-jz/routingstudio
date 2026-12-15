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
          if (data?['issue'] case final String issue)
            _Notice(issue, warning: true)
          else if (addresses.isEmpty)
            const Text('尚未取得活动网络接口地址。')
          else
            for (final address in addresses)
              SelectableText('${address['name']}：${address['address']}'),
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

bool _ruleMatched(Json record) {
  if (record['ruleMatched'] case final bool matched) return matched;
  // 旧版核心把匹配前的占位文字和兜底拒绝原因也写在规则字段。
  return switch (record['matchedRule']) {
    null || '' || '尚未完成规则匹配' || '未匹配规则，拒绝连接' || '无法确认来源进程，进程规则要求拒绝' => false,
    _ => true,
  };
}

bool _closedNormally(Json record) {
  if (record['closedNormally'] case final bool closed) return closed;
  // 热更新可能保留旧宿主；仅兼容旧核心明确标记的正常关闭，不推断取消或超时。
  final problem = record['problem'] as String?;
  return problem != null &&
      (problem == '代理停止，连接已关闭' ||
          problem.startsWith('来源应用已关闭连接') ||
          problem.startsWith('来源应用已断开') ||
          problem.startsWith('来源侧 TCP 连接已重置'));
}

bool _awaitsUniVpnAuth(Json record) =>
    record['certificatePending'] != true &&
    (record['problem'] as String?)?.startsWith('UniVPN 账号未认证') == true;

bool _isConnectionFailure(Json record) =>
    record['problem'] != null &&
    !_closedNormally(record) &&
    record['certificatePending'] != true &&
    !_awaitsUniVpnAuth(record);

class _RoutingFeedback extends StatelessWidget {
  const _RoutingFeedback({
    required this.data,
    required this.onConnections,
    required this.copy,
  });
  final Json data;
  final VoidCallback onConnections;
  final Future<void> Function(String) copy;

  @override
  Widget build(BuildContext context) {
    final capture = data['capture'] as Json?;
    final localOnly = capture?['mode'] == 'manual';
    final records = (data['records'] as List? ?? const []).cast<Json>();
    final verified = records.where(_ruleMatched).toList();
    final closed = verified.where(_closedNormally).length;
    final pending = verified
        .where((record) => record['certificatePending'] == true)
        .length;
    final unauthenticated = verified.where(_awaitsUniVpnAuth).length;
    final forwarded = verified
        .where((record) => record['problem'] == null)
        .length;
    final failures = verified.where(_isConnectionFailure);
    final rejected = failures
        .where(
          (record) =>
              record['problem'] == '规则拒绝连接' ||
              record['problem'] == '规则拒绝 UDP 请求。',
        )
        .length;
    final failed = failures.length - rejected;
    final summary = switch (verified.length) {
      0 => records.isEmpty ? '等待应用流量' : '尚未确认规则命中',
      _ when forwarded > 0 => '已观察到规则命中',
      _ when failed > 0 => '已命中规则，出口连接失败',
      _ when pending > 0 => '已命中规则，证书待确认',
      _ when unauthenticated > 0 => '已命中规则，UniVPN 待认证',
      _ when rejected > 0 => '已命中拒绝规则',
      _ => '已命中规则，连接已关闭',
    };
    final addresses = (data['addresses'] as List? ?? const []).cast<Json>();
    final defaultAddress = addresses
        .where((address) => address['key'] == null)
        .firstOrNull;
    final activePort = defaultAddress?['activePort'] as int?;
    return Wrap(
      crossAxisAlignment: WrapCrossAlignment.center,
      spacing: 8,
      children: [
        if (verified.isEmpty)
          Text(summary, style: const TextStyle(color: gray))
        else
          Tooltip(
            message:
                '${verified.length} 条匹配 · $forwarded 条已转发 · $rejected 条规则拒绝 · $closed 条正常关闭'
                '${pending > 0 ? ' · $pending 条证书待确认' : ''}'
                '${unauthenticated > 0 ? ' · $unauthenticated 条待认证' : ''}'
                '${failed > 0 ? ' · $failed 条出口失败' : ''}。'
                '走 DIRECT（直连）时，即使已转发也可能显示本机 IP。',
            child: Text(summary, style: const TextStyle(color: gray)),
          ),
        TextButton(onPressed: onConnections, child: const Text('检查规则生效')),
        if (localOnly && activePort != null && activePort != 0)
          TextButton.icon(
            onPressed: () => copy('127.0.0.1:$activePort'),
            icon: const Icon(Icons.copy_rounded, size: 16),
            label: const Text('复制默认代理地址'),
          ),
      ],
    );
  }
}

class _ApplicationRouteDiagnosis extends StatelessWidget {
  const _ApplicationRouteDiagnosis(this.data);
  final Json data;

  @override
  Widget build(BuildContext context) {
    final hops = (data['localHops'] as List).cast<Json>();
    final active = data['activeConnections'] as int;
    final selected = data['selectedOutletConnections'] as int;
    final outlets = (data['observedOutlets'] as List).cast<String>();
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          '分流诊断 · ${data['checkedAt']}',
          style: const TextStyle(color: gray),
        ),
        if (data['issue'] case final String issue)
          _Notice(issue, warning: true)
        else ...[
          if (data['enabled'] == false)
            const Text('规则已停用；已有连接可能继续保持原出口，新连接会匹配剩余规则。')
          else if (data['running'] != true)
            const Text('代理未运行，已保存的规则还没有接管应用流量。')
          else if (data['pendingChanges'] == true)
            const Text('规则有待应用变更，当前连接仍使用之前的运行配置。')
          else if (data['captureMode'] == 'tun' &&
              data['captureActive'] != true)
            const Text('系统流量接入尚未确认，不能据此判断应用已被接管。')
          else if (data['connectionsFresh'] != true)
            const Text('连接快照尚未更新，暂不能确认这条规则的实际出口。')
          else if (active == 0)
            const Text('尚未观察到此应用经过本工作台的实时连接，不能确认出口已生效。')
          else ...[
            Text('$active 条实时连接，$selected 条使用配置的出口。'),
            if (selected < active)
              Text('观察到的出口：${outlets.join('、')}。热应用保留了已有连接，应用重新连接后才会匹配新规则。'),
          ],
          for (final hop in hops)
            Padding(
              padding: const EdgeInsets.only(top: 8),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(
                    hop['managed'] == true
                        ? '已接入本工作台 · ${hop['connections']} 条'
                        : '检测到其他本机连接 · ${hop['connections']} 条',
                    style: const TextStyle(fontWeight: FontWeight.w600),
                  ),
                  if (hop['managed'] != true)
                    const Text('若应用仍复用之前的代理连接，暂时无法确认这些连接的原始应用和出口。'),
                ],
              ),
            ),
          if (hops.any((hop) => hop['managed'] != true))
            const Padding(
              padding: EdgeInsets.only(top: 6),
              child: Text(
                '本机回环连接保持排除，局域网目标继续按规则分流。',
                style: TextStyle(color: gray),
              ),
            ),
        ],
      ],
    );
  }
}

class _ExitCheckProgress extends StatelessWidget {
  const _ExitCheckProgress();

  @override
  Widget build(BuildContext context) => Semantics(
    liveRegion: true,
    child: const Padding(
      padding: EdgeInsets.symmetric(vertical: 6),
      child: Row(
        children: [
          Icon(Icons.hourglass_top_rounded, size: 16, color: accent),
          SizedBox(width: 9),
          Expanded(child: Text('正在检测出口 IP…')),
        ],
      ),
    ),
  );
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
