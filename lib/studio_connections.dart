part of 'studio.dart';

enum _ConnectionMode {
  live('实时连接', 'connection-tab-live'),
  records('连接记录', 'connection-tab-history'),
  logs('运行日志', 'connection-tab-logs');

  const _ConnectionMode(this.label, this.tabKey);
  final String label;
  final String tabKey;
}

const _connectionScope = '仅监控经过本工作台的流量，不读取 UniVPN 或 Clash 的外部连接。';

String _trafficBytes(int bytes) {
  if (bytes >= 1024 * 1024 * 1024) {
    return '${(bytes / (1024 * 1024 * 1024)).toStringAsFixed(1)} GiB';
  }
  if (bytes >= 1024 * 1024) {
    return '${(bytes / (1024 * 1024)).toStringAsFixed(1)} MiB';
  }
  if (bytes >= 1024) return '${(bytes / 1024).toStringAsFixed(1)} KiB';
  return '$bytes B';
}

class _ConnectionProbe extends StatelessWidget {
  const _ConnectionProbe({required this.onCheck});
  final VoidCallback? onCheck;

  @override
  Widget build(BuildContext context) => Padding(
    padding: const EdgeInsets.only(top: 8),
    child: _Panel(
      padding: const EdgeInsets.all(14),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Text(
            '通过默认入口检测出口 IP。$_exitCheckDisclosure',
            style: TextStyle(color: gray),
          ),
          const SizedBox(height: 6),
          OutlinedButton.icon(
            onPressed: onCheck,
            icon: const Icon(Icons.public, size: 16),
            label: const Text('检测入口连接'),
          ),
        ],
      ),
    ),
  );
}

class _LiveConnections extends StatelessWidget {
  const _LiveConnections({
    required this.connections,
    required this.monitoring,
    required this.stale,
    required this.issue,
    required this.running,
    required this.probe,
    required this.onRoute,
  });

  final List<Json> connections;
  final bool monitoring;
  final bool stale;
  final String? issue;
  final bool running;
  final Widget? probe;
  final Future<void> Function(int, String)? onRoute;

  @override
  Widget build(BuildContext context) => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      _Section(
        title: stale ? '连接快照（待刷新）' : '实时连接',
        caption: '${connections.length} 条 · $_connectionScope',
      ),
      const SizedBox(height: 13),
      if (stale) ...[
        const _Notice('连接快照已过期，目标和流量计数可能已变化；恢复读取后会自动刷新。', warning: true),
        const SizedBox(height: 8),
      ],
      if (issue case final message?) ...[
        _Notice(message, warning: true),
        const SizedBox(height: 8),
      ],
      if (connections.isEmpty) ...[
        _Empty(
          icon: Icons.cable_rounded,
          title: switch ((running, issue, monitoring)) {
            (false, _, _) => '代理未启动',
            (_, String(), _) => '暂时无法读取实时连接',
            (_, _, false) => '实时连接监控尚未就绪',
            _ => '当前没有实时连接',
          },
          description: running
              ? '将本机代理地址填入目标应用，再从该应用发起连接。'
              : '启动代理后，可以在这里查看正在经过本工作台的连接。',
        ),
        ?probe,
      ],
      for (final item in connections)
        Padding(
          key: ValueKey(item['id']),
          padding: const EdgeInsets.only(bottom: 7),
          child: _Panel(
            padding: const EdgeInsets.fromLTRB(14, 10, 14, 10),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Row(
                  children: [
                    Expanded(
                      child: Text(
                        '目标：${item['target']}',
                        style: const TextStyle(fontWeight: FontWeight.w700),
                      ),
                    ),
                    _ConnectionActions(item: item, onRoute: onRoute),
                  ],
                ),
                const SizedBox(height: 3),
                Text(
                  '应用：${switch (item['process']) {
                    final String process when process.isNotEmpty => process,
                    _ => '未识别',
                  }} · ${item['network']}',
                ),
                Text('实际出口：${item['outlet']}'),
                Text(
                  '命中规则：${_matchedRuleLabel(item['matchedRule'] as String?, missing: '未提供')}',
                ),
                const SizedBox(height: 3),
                Wrap(
                  spacing: 12,
                  runSpacing: 3,
                  children: [
                    Text('上传：${_trafficBytes(item['upload'] as int)}'),
                    Text('下载：${_trafficBytes(item['download'] as int)}'),
                    Text(
                      '开始：${item['startedAt']}',
                      style: const TextStyle(color: gray),
                    ),
                  ],
                ),
              ],
            ),
          ),
        ),
    ],
  );
}

class _RuntimeLogs extends StatefulWidget {
  const _RuntimeLogs({
    required this.logs,
    required this.search,
    required this.copy,
    required this.onRoute,
  });
  final List<Json> logs;
  final TextEditingController search;
  final Future<void> Function(String, String) copy;
  final Future<void> Function(int, String)? onRoute;

  @override
  State<_RuntimeLogs> createState() => _RuntimeLogsState();
}

class _RuntimeLogsState extends State<_RuntimeLogs> {
  String _metadata(Json item) =>
      '${item['time']} · ${item['level']} · ${item['source']}';

  @override
  Widget build(BuildContext context) {
    final query = widget.search.text.trim().toLowerCase();
    final visible = widget.logs
        .where(
          (item) => '${_metadata(item)} ${item['message']}'
              .toLowerCase()
              .contains(query),
        )
        .toList();
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        const _Section(
          title: '运行日志',
          caption: '最新在前，最多 200 条，仅保留在内存中。可查看启动、监听、热更新、导入和失败事件。',
        ),
        const SizedBox(height: 13),
        TextField(
          key: const ValueKey('log-search'),
          controller: widget.search,
          decoration: const InputDecoration(
            labelText: '搜索运行日志',
            prefixIcon: Icon(Icons.search_rounded),
          ),
          onChanged: (_) => setState(() {}),
        ),
        const SizedBox(height: 8),
        Wrap(
          alignment: WrapAlignment.spaceBetween,
          crossAxisAlignment: WrapCrossAlignment.center,
          spacing: 8,
          children: [
            Text('显示 ${visible.length} / ${widget.logs.length} 条'),
            OutlinedButton.icon(
              onPressed: visible.isEmpty
                  ? null
                  : () => widget.copy(
                      visible
                          .map(
                            (item) => '${_metadata(item)}  ${item['message']}',
                          )
                          .join('\n'),
                      '已复制当前显示的日志。',
                    ),
              icon: const Icon(Icons.copy_rounded, size: 16),
              label: const Text('复制可见日志'),
            ),
          ],
        ),
        const SizedBox(height: 8),
        if (visible.isEmpty)
          _Empty(
            icon: Icons.receipt_long_outlined,
            title: widget.logs.isEmpty ? '暂无运行日志' : '没有匹配的运行日志',
            description: widget.logs.isEmpty
                ? '工作台启动代理、监听端口或导入站点后，相应事件会显示在这里。'
                : '可按时间、级别、来源或内容重新搜索。',
          ),
        for (final item in visible)
          Padding(
            padding: const EdgeInsets.only(bottom: 7),
            child: _Panel(
              padding: const EdgeInsets.fromLTRB(14, 10, 14, 10),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Row(
                    children: [
                      Expanded(
                        child: Text(
                          _metadata(item),
                          style: const TextStyle(color: gray),
                        ),
                      ),
                      _ConnectionActions(item: item, onRoute: widget.onRoute),
                    ],
                  ),
                  const SizedBox(height: 3),
                  Text(item['message'] as String),
                ],
              ),
            ),
          ),
      ],
    );
  }
}

class _ConnectionActions extends StatelessWidget {
  const _ConnectionActions({required this.item, required this.onRoute});
  final Json item;
  final Future<void> Function(int, String)? onRoute;

  @override
  Widget build(BuildContext context) {
    final host = item['host'] as String?;
    final process = item['process'] as String?;
    final domain =
        host != null &&
            host.contains('.') &&
            InternetAddress.tryParse(host) == null
        ? host
        : null;
    final application =
        process != null && process.toLowerCase().endsWith('.exe')
        ? process
        : null;
    if (domain == null && application == null) return const SizedBox.shrink();
    return PopupMenuButton<({int kind, String target})>(
      tooltip: '快捷分流',
      enabled: onRoute != null,
      icon: const Icon(Icons.alt_route_rounded, size: 20),
      onSelected: (value) => onRoute!(value.kind, value.target),
      itemBuilder: (_) => [
        if (domain != null)
          PopupMenuItem(
            value: (kind: 1, target: domain),
            child: Text('域名：$domain'),
          ),
        if (application != null)
          PopupMenuItem(
            value: (kind: 0, target: application),
            child: Text('应用：$application'),
          ),
      ],
    );
  }
}
