part of 'studio.dart';

Future<void> _showConnectionTrace(
  BuildContext context, {
  required String flowId,
  required String target,
  required Future<Json> Function(String flowId, int after) readTrace,
  StudioCommand? command,
}) => showDialog<void>(
  context: context,
  builder: (_) => _ConnectionTraceDialog(
    flowId: flowId,
    target: target,
    readTrace: readTrace,
    command: command,
  ),
);

class _ConnectionTraceDialog extends StatefulWidget {
  const _ConnectionTraceDialog({
    required this.flowId,
    required this.target,
    required this.readTrace,
    required this.command,
  });

  final String flowId;
  final String target;
  final Future<Json> Function(String flowId, int after) readTrace;
  final StudioCommand? command;

  @override
  State<_ConnectionTraceDialog> createState() => _ConnectionTraceDialogState();
}

class _ConnectionTraceDialogState extends State<_ConnectionTraceDialog> {
  Json? _page;
  int _after = 0;
  bool _busy = false;
  String? _issue;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load({int? after, bool? record}) async {
    final cursor = after ?? _after;
    setState(() {
      _busy = true;
      _issue = null;
    });
    try {
      if (record != null) {
        final error = await widget.command!(
          record ? 'startTrace' : 'stopTrace',
          {'flowId': widget.flowId},
        );
        if (!mounted) return;
        if (error != null) throw BridgeFailure(error);
        _page = {..._page!, 'recording': record};
      }
      final page = await widget.readTrace(widget.flowId, cursor);
      if (!mounted) return;
      _page = page;
      _after = cursor;
    } on BridgeFailure catch (error) {
      _issue = error.message;
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final page = _page;
    final items = (page?['items'] as List? ?? const []).cast<Json>();
    final recording = page?['recording'] == true;
    final ended = page?['ended'] == true;
    final canRecord = widget.command != null && !ended;
    final dropped = page?['dropped'] as int? ?? 0;
    return Dialog(
      insetPadding: const EdgeInsets.symmetric(horizontal: 16, vertical: 20),
      child: SizedBox(
        width: 780,
        height: 600,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Padding(
              padding: const EdgeInsets.fromLTRB(20, 14, 12, 12),
              child: Row(
                children: [
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          '连接报文',
                          style: Theme.of(context).textTheme.titleLarge,
                        ),
                        Text(
                          widget.target,
                          style: const TextStyle(color: gray),
                          maxLines: 2,
                          overflow: TextOverflow.ellipsis,
                        ),
                      ],
                    ),
                  ),
                  IconButton(
                    tooltip: '关闭报文详情',
                    onPressed: () => Navigator.of(context).pop(),
                    icon: const Icon(Icons.close_rounded),
                  ),
                ],
              ),
            ),
            Padding(
              padding: const EdgeInsets.fromLTRB(20, 0, 12, 10),
              child: Wrap(
                spacing: 8,
                runSpacing: 6,
                crossAxisAlignment: WrapCrossAlignment.center,
                children: [
                  if (canRecord)
                    FilledButton.icon(
                      onPressed: _busy || page == null || _issue != null
                          ? null
                          : () => _load(record: !recording),
                      icon: Icon(
                        recording
                            ? Icons.stop_rounded
                            : Icons.fiber_manual_record,
                        size: 16,
                      ),
                      label: Text(recording ? '停止记录' : '开始记录'),
                    ),
                  OutlinedButton.icon(
                    onPressed: _busy ? null : () => _load(),
                    icon: const Icon(Icons.refresh_rounded, size: 16),
                    label: const Text('刷新报文'),
                  ),
                  if (page != null)
                    Text(
                      ended
                          ? '连接已结束'
                          : recording
                          ? '正在记录'
                          : '记录未开启',
                      style: TextStyle(color: recording ? green : gray),
                    ),
                ],
              ),
            ),
            if (_busy)
              const LinearProgressIndicator(minHeight: 2)
            else
              const Divider(height: 2),
            Expanded(
              child: ListView(
                padding: const EdgeInsets.fromLTRB(20, 13, 20, 20),
                children: [
                  if (recording || canRecord)
                    Text(
                      recording
                          ? '仅记录开启后的字节。关闭详情后仍会记录，可在此停止。'
                          : '开启后只记录后续字节，记录仅保留在内存中。',
                      style: const TextStyle(color: gray),
                    ),
                  const Padding(
                    padding: EdgeInsets.only(top: 6),
                    child: Text(
                      '网卡报文显示应用接入与回注的数据；流字节显示出口读写的数据。HTTPS 保留 TLS 密文。',
                      style: TextStyle(color: gray, fontSize: 12),
                    ),
                  ),
                  if (_issue case final message?) ...[
                    const SizedBox(height: 8),
                    _Notice(message, warning: true),
                  ],
                  if (dropped > 0) ...[
                    const SizedBox(height: 8),
                    _Notice(
                      '已丢失 $dropped 条记录。并发写入或超出内存上限时可能丢弃记录。',
                      warning: true,
                    ),
                  ],
                  if (page != null && items.isEmpty) ...[
                    const SizedBox(height: 12),
                    Text(
                      recording ? '此页暂无报文。产生流量后可刷新。' : '此页没有保留的报文。',
                      style: const TextStyle(color: gray),
                    ),
                  ],
                  if (page != null && (_after != 0 || page['hasMore'] == true))
                    Padding(
                      padding: const EdgeInsets.symmetric(vertical: 4),
                      child: Wrap(
                        spacing: 4,
                        children: [
                          TextButton(
                            onPressed: _busy || _after == 0
                                ? null
                                : () => _load(after: 0),
                            child: const Text('最早一页'),
                          ),
                          TextButton(
                            onPressed: _busy || page['hasMore'] != true
                                ? null
                                : () => _load(after: page['nextAfter'] as int),
                            child: const Text('下一页'),
                          ),
                        ],
                      ),
                    ),
                  for (final item in items) _traceTile(item),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }

  Widget _traceTile(Json item) {
    final sequence = item['sequence'] as int;
    final time = DateTime.parse(item['time'] as String).toLocal();
    final timestamp = time
        .toIso8601String()
        .substring(0, 23)
        .replaceFirst('T', ' ');
    final direction = item['direction'] == 'outbound' ? '上传' : '下载';
    final kind = item['kind'] == 'packet' ? 'IP 报文' : '流字节';
    final length = _trafficBytes(item['length'] as int);
    final captured = _trafficBytes(item['capturedLength'] as int);
    final truncated = item['truncated'] == true;
    return ExpansionTile(
      key: ValueKey('trace-$sequence'),
      tilePadding: const EdgeInsets.symmetric(horizontal: 4),
      childrenPadding: const EdgeInsets.fromLTRB(4, 0, 4, 12),
      title: Text('#$sequence · $direction · $kind'),
      subtitle: Text(
        truncated
            ? '$timestamp · $length · 已截断，保留 $captured'
            : '$timestamp · $length',
      ),
      children: [_ConnectionTraceDetail(item: item)],
    );
  }
}

class _ConnectionTraceDetail extends StatefulWidget {
  const _ConnectionTraceDetail({required this.item});

  final Json item;

  @override
  State<_ConnectionTraceDetail> createState() => _ConnectionTraceDetailState();
}

class _ConnectionTraceDetailState extends State<_ConnectionTraceDetail> {
  static const _hexPageSize = 512;
  static const _textPageSize = 1024;
  bool _showText = false;
  int _offset = 0;

  void _viewText(bool value) => setState(() {
    _showText = value;
    _offset = 0;
  });

  @override
  Widget build(BuildContext context) {
    final item = widget.item;
    final headers = item['headers'] as Json?;
    final hex = item['hex'] as String;
    final text = item['text'] as String?;
    final runes = _showText ? text!.runes.toList() : null;
    final length = runes?.length ?? hex.length ~/ 2;
    final pageSize = _showText ? _textPageSize : _hexPageSize;
    final end = math.min(_offset + pageSize, length);
    final data = runes == null
        ? _hexLines(hex, end)
        : String.fromCharCodes(runes.getRange(_offset, end));
    final formatHint = switch (item['content']) {
      'encrypted' => 'TLS 原始字节（加密）',
      'unknown' => '字节格式未识别',
      _ => null,
    };
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (headers != null)
          _traceHeaders(headers)
        else if (item['kind'] == 'packet')
          const Text('无法解析此报文的协议头。', style: TextStyle(color: gray))
        else
          const Text('流字节无 IP 或传输层报文头。', style: TextStyle(color: gray)),
        const SizedBox(height: 7),
        Wrap(
          spacing: 8,
          runSpacing: 4,
          crossAxisAlignment: WrapCrossAlignment.center,
          children: [
            ChoiceChip(
              label: const Text('Hex'),
              selected: !_showText,
              onSelected: (_) => _viewText(false),
            ),
            ChoiceChip(
              label: const Text('文本'),
              selected: _showText,
              onSelected: text == null ? null : (_) => _viewText(true),
            ),
            if (formatHint != null)
              Text(formatHint, style: const TextStyle(color: gray)),
          ],
        ),
        const SizedBox(height: 6),
        if (data.isEmpty)
          const Text('没有载荷文本。', style: TextStyle(color: gray))
        else
          _Panel(
            padding: const EdgeInsets.all(10),
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxHeight: 200),
              child: SingleChildScrollView(
                child: SingleChildScrollView(
                  scrollDirection: Axis.horizontal,
                  child: SelectableText(
                    data,
                    style: const TextStyle(
                      fontFamily: 'Consolas',
                      fontSize: 12,
                    ),
                  ),
                ),
              ),
            ),
          ),
        if (length > pageSize)
          Wrap(
            spacing: 8,
            crossAxisAlignment: WrapCrossAlignment.center,
            children: [
              Text(
                '${_offset + 1}–$end / $length ${_showText ? '字符' : '字节'}',
                style: const TextStyle(color: gray),
              ),
              TextButton(
                onPressed: _offset == 0
                    ? null
                    : () => setState(() => _offset -= pageSize),
                child: const Text('上一段'),
              ),
              TextButton(
                onPressed: end == length
                    ? null
                    : () => setState(() => _offset = end),
                child: const Text('下一段'),
              ),
            ],
          ),
      ],
    );
  }

  String _hexLines(String hex, int end) {
    final lines = StringBuffer();
    for (var index = _offset; index < end; index++) {
      if (index % 16 == 0) {
        if (index != _offset) lines.writeln();
        lines.write('${index.toRadixString(16).padLeft(4, '0')}  ');
      } else {
        lines.write(' ');
      }
      lines.write(hex.substring(index * 2, index * 2 + 2));
    }
    return lines.toString();
  }
}

Widget _traceHeaders(Json headers) {
  final ipv6 = headers['ipVersion'] == 6;
  final protocol = headers['protocol'] as String;
  final source = headers['sourceAddress'];
  final destination = headers['destinationAddress'];
  return Wrap(
    spacing: 12,
    runSpacing: 3,
    children: [
      Text('IPv${headers['ipVersion']} · ${protocol.toUpperCase()}'),
      Text('源 ${ipv6 ? '[$source]' : source}:${headers['sourcePort']}'),
      Text(
        '目的 ${ipv6 ? '[$destination]' : destination}:${headers['destinationPort']}',
      ),
      Text(ipv6 ? '跳数上限 ${headers['hopLimit']}' : 'TTL ${headers['hopLimit']}'),
      Text('IP 头 ${headers['ipHeaderLength']} B'),
      if (headers['ipChecksum'] case final int checksum)
        Text('IP 校验和 ${_traceChecksum(checksum)}'),
      Text('传输层头 ${headers['transportHeaderLength']} B'),
      Text('载荷 ${headers['payloadLength']} B'),
      Text(
        '${protocol.toUpperCase()} 校验和 ${_traceChecksum(headers['transportChecksum'] as int)}',
      ),
      if (protocol == 'tcp') ...[
        Text('序列号 ${headers['tcpSequence']}'),
        Text('确认号 ${headers['tcpAcknowledgment']}'),
        Text('标志 ${headers['tcpFlags']}'),
        Text('窗口 ${headers['tcpWindow']}'),
        if (headers['tcpUrgent'] != 0) Text('紧急指针 ${headers['tcpUrgent']}'),
      ] else
        Text('UDP 长度 ${headers['udpLength']} B'),
    ],
  );
}

String _traceChecksum(int checksum) =>
    '0x${checksum.toRadixString(16).padLeft(4, '0')}';
