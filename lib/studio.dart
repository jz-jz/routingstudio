import 'dart:math' as math;

import 'package:file_selector/file_selector.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'bridge.dart';

part 'studio_components.dart';

const paper = Color(0xfff5f6f9);
const surface = Colors.white;
const ink = Color(0xff181d2b);
const gray = Color(0xff566075);
const hairline = Color(0xffe0e4ee);
const controlOutline = Color(0xff6b7589);
const accent = Color(0xff3b4fcb);
const accentWash = Color(0xffeef0ff);
const caution = Color(0xff9e342a);
const green = Color(0xff196746);
const routeKinds = ['应用入口', '域名后缀', 'IP ＋ 端口'];
const pages = ['规则', '代理地址', '连接', '配置'];
const icons = [
  Icons.alt_route_rounded,
  Icons.lan_outlined,
  Icons.show_chart_rounded,
  Icons.tune_rounded,
];
typedef StudioCommand = Future<String?> Function(String, [Json]);

ThemeData studioTheme() => ThemeData(
  useMaterial3: true,
  scaffoldBackgroundColor: paper,
  colorScheme: ColorScheme.fromSeed(seedColor: accent).copyWith(
    primary: accent,
    surface: surface,
    onSurface: ink,
    outline: controlOutline,
    outlineVariant: hairline,
    error: caution,
  ),
  fontFamily: 'Segoe UI',
  fontFamilyFallback: const ['Microsoft YaHei UI', 'Noto Sans CJK SC'],
  inputDecorationTheme: InputDecorationTheme(
    filled: true,
    fillColor: surface,
    border: OutlineInputBorder(borderRadius: BorderRadius.circular(10)),
    focusedBorder: OutlineInputBorder(
      borderRadius: BorderRadius.circular(10),
      borderSide: const BorderSide(color: accent, width: 2),
    ),
    helperMaxLines: 2,
  ),
  dividerTheme: const DividerThemeData(color: hairline),
  filledButtonTheme: FilledButtonThemeData(
    style: FilledButton.styleFrom(
      backgroundColor: accent,
      foregroundColor: Colors.white,
      minimumSize: const Size(0, 43),
      padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 10),
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(8)),
    ),
  ),
);

class Studio extends StatefulWidget {
  const Studio({
    super.key,
    required this.page,
    required this.onNavigate,
    required this.snapshot,
    required this.working,
    required this.command,
    this.platformNotice,
  });
  final int page;
  final ValueChanged<int> onNavigate;
  final Json snapshot;
  final bool working;
  final StudioCommand command;
  final String? platformNotice;

  @override
  State<Studio> createState() => _StudioState();
}

class _StudioState extends State<Studio> {
  int selected = 0;
  bool onlyFailures = false;
  final pageStorage = PageStorageBucket();
  Json get data => widget.snapshot;
  bool get idle =>
      !widget.working &&
      data['busy'] != true &&
      data['running'] != true &&
      widget.platformNotice == null;
  bool get editable => idle && data['profile'] != null;
  List<Json> rows(String key) => (data[key] as List? ?? const []).cast<Json>();
  String get runtimeStatus => switch (data) {
    _ when widget.platformNotice != null => '不可用',
    _ when data.isEmpty => '正在读取',
    {'busy': true, 'status': final String status} => status,
    {'running': true} => '代理运行中',
    {'canStart': true} => '代理已停止',
    _ => '待配置',
  };
  String get setupHint => switch ((data['profile'], data['core'])) {
    (null, null) => '先导入 Clash 配置，再选择 Mihomo 核心。',
    (null, _) => '还需导入 Clash 配置。',
    (_, null) => '还需选择 Mihomo 核心。',
    _ => '配置和核心仅供此工作区使用，不会修改原配置或接管系统流量。',
  };

  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, bounds) {
      final narrow = bounds.maxWidth < 730;
      final padding = narrow ? 17.0 : 34.0;
      return Scaffold(
        body: SafeArea(
          child: Column(
            children: [
              _Header(
                page: widget.page,
                narrow: narrow,
                showWorkspaceLabel: bounds.maxWidth >= 840,
                navigate: widget.onNavigate,
              ),
              _RuntimeBar(
                narrow: narrow,
                running: data['running'] == true,
                status: runtimeStatus,
                profile: data['profile'] as String?,
                addresses: data['running'] == true && widget.page != 1
                    ? () => widget.onNavigate(1)
                    : null,
                action: _runtimeAction(),
              ),
              Expanded(
                child: PageStorage(
                  bucket: pageStorage,
                  child: SingleChildScrollView(
                    key: PageStorageKey('page-${widget.page}'),
                    padding: EdgeInsets.fromLTRB(
                      padding,
                      narrow ? 16 : 23,
                      padding,
                      32,
                    ),
                    child: Center(
                      child: ConstrainedBox(
                        constraints: const BoxConstraints(maxWidth: 1120),
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.stretch,
                          children: [
                            if (widget.platformNotice case final notice?)
                              Padding(
                                padding: const EdgeInsets.only(bottom: 16),
                                child: _Notice(notice, warning: true),
                              )
                            else if (data['warning'] == true &&
                                (data['message'] as String?)?.isNotEmpty ==
                                    true)
                              Padding(
                                padding: const EdgeInsets.only(bottom: 16),
                                child: _Notice(
                                  data['message'] as String,
                                  warning: true,
                                ),
                              ),
                            switch (widget.page) {
                              0 => _rules(narrow),
                              1 => _addresses(),
                              2 => _connections(),
                              _ => _configuration(narrow),
                            },
                          ],
                        ),
                      ),
                    ),
                  ),
                ),
              ),
            ],
          ),
        ),
        bottomNavigationBar: narrow
            ? NavigationBar(
                height: 66,
                backgroundColor: surface,
                indicatorColor: accentWash,
                selectedIndex: widget.page,
                onDestinationSelected: widget.onNavigate,
                destinations: [
                  for (var index = 0; index < pages.length; index++)
                    NavigationDestination(
                      icon: Icon(icons[index]),
                      label: pages[index],
                    ),
                ],
              )
            : null,
      );
    },
  );

  Widget _runtimeAction() {
    final busy = data['busy'] == true;
    final running = data['running'] == true;
    final canStart = data['canStart'] == true;
    final canCancel = data['canCancel'] == true;
    final setup = !busy && !running && !canStart && data.isNotEmpty;
    return FilledButton.icon(
      key: const ValueKey('runtime'),
      style: FilledButton.styleFrom(
        backgroundColor: running ? accentWash : accent,
        foregroundColor: running ? accent : Colors.white,
        minimumSize: const Size(0, 40),
        padding: const EdgeInsets.symmetric(horizontal: 12),
      ),
      onPressed:
          widget.working ||
              widget.platformNotice != null ||
              (!canStart && !canCancel && !running && !setup)
          ? null
          : () {
              if (setup) {
                widget.onNavigate(3);
              } else {
                _perform(
                  busy
                      ? 'cancel'
                      : running
                      ? 'stop'
                      : 'start',
                );
              }
            },
      icon: Icon(
        running
            ? Icons.stop_rounded
            : busy
            ? Icons.close_rounded
            : setup
            ? Icons.arrow_forward_rounded
            : Icons.play_arrow_rounded,
        size: 19,
      ),
      label: Text(
        running
            ? '停止代理'
            : busy
            ? (canCancel ? '取消操作' : '处理中')
            : setup
            ? '前往配置'
            : '启动代理',
      ),
    );
  }

  Widget _rules(bool narrow) {
    final rules = rows('rules');
    final current = rules.isEmpty ? -1 : math.min(selected, rules.length - 1);
    final list = Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (rules.isEmpty)
          _Empty(
            icon: icons[0],
            title: data['profile'] == null ? '还没有配置' : '还没有自定义规则',
            description: data['profile'] == null
                ? setupHint
                : '没有自定义规则时，直接使用原配置的匹配顺序。',
            action: data['profile'] == null
                ? TextButton(
                    onPressed: () => widget.onNavigate(3),
                    child: const Text('打开配置'),
                  )
                : null,
          )
        else
          _RuleList(
            narrow: narrow,
            rows: [
              for (var index = 0; index < rules.length; index++)
                _RuleTile(
                  key: ValueKey('rule-$index'),
                  rule: rules[index],
                  index: index,
                  narrow: narrow,
                  selected: current == index,
                  onTap: () {
                    setState(() => selected = index);
                    if (narrow) _showRuleDetails(index, rules);
                  },
                ),
            ],
          ),
      ],
    );
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Section(
          title: '分流规则',
          caption:
              '${rules.length} 条 · 按顺序匹配${data['dirty'] == true ? ' · 未保存' : ''}',
          action: FilledButton.icon(
            key: const ValueKey('new-rule'),
            onPressed: editable ? () => _edit(-1) : null,
            icon: const Icon(Icons.add_rounded, size: 19),
            label: const Text('新建规则'),
          ),
        ),
        if (data['profile'] != null) ...[
          const SizedBox(height: 7),
          Wrap(
            spacing: narrow ? 0 : 6,
            children: [
              Tooltip(
                message: data['dirty'] == true ? '先保存当前修改' : '打开本地规则文件',
                child: TextButton(
                  onPressed: editable && data['dirty'] != true
                      ? _openRules
                      : null,
                  child: const Text('打开规则'),
                ),
              ),
              TextButton(
                onPressed:
                    data['dirty'] == true &&
                        !widget.working &&
                        data['busy'] != true
                    ? _saveRules
                    : null,
                child: const Text('保存规则'),
              ),
              TextButton(
                onPressed:
                    rules.isNotEmpty && !widget.working && data['busy'] != true
                    ? _exportRules
                    : null,
                child: const Text('导出脚本'),
              ),
            ],
          ),
        ],
        const SizedBox(height: 17),
        if (narrow || current < 0)
          list
        else
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Expanded(child: list),
              const SizedBox(width: 18),
              SizedBox(width: 268, child: _inspector(current, rules)),
            ],
          ),
      ],
    );
  }

  Future<void> _showRuleDetails(int index, List<Json> rules) async {
    final action = await showModalBottomSheet<String>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      showDragHandle: true,
      backgroundColor: surface,
      barrierColor: const Color(0x66181d2b),
      constraints: const BoxConstraints(maxWidth: 600),
      builder: (context) => SafeArea(
        top: false,
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(14, 0, 14, 14),
          child: _inspector(
            index,
            rules,
            close: (action) => Navigator.pop(context, action),
          ),
        ),
      ),
    );
    if (mounted && editable && action != null) {
      await _ruleAction(action, index);
    }
  }

  Future<void> _ruleAction(String action, int index) => switch (action) {
    'up' => _move(index, -1),
    'down' => _move(index, 1),
    'remove' => _remove(index),
    _ => _edit(index),
  };

  Widget _inspector(
    int index,
    List<Json> rules, {
    ValueChanged<String?>? close,
  }) {
    final rule = rules[index];
    final port = rule['port'] as String;
    void act(String action) {
      if (close == null) {
        _ruleAction(action, index);
      } else {
        close(action);
      }
    }

    return _Panel(
      padding: const EdgeInsets.all(19),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Expanded(
                child: Semantics(
                  header: true,
                  child: const Text(
                    '规则详情',
                    style: TextStyle(fontWeight: FontWeight.w700, fontSize: 16),
                  ),
                ),
              ),
              _Chip('优先级 ${index + 1}'),
              if (close != null)
                IconButton(
                  tooltip: '关闭详情',
                  onPressed: () => close(null),
                  icon: const Icon(Icons.close_rounded),
                ),
            ],
          ),
          const SizedBox(height: 16),
          _PathNode(
            '匹配条件 · ${routeKinds[rule['kind'] as int]}',
            '${rule['target']}${port.isEmpty ? '' : ' · 端口 $port'}',
          ),
          const Padding(
            padding: EdgeInsets.only(left: 9),
            child: SizedBox(
              height: 17,
              child: VerticalDivider(width: 1, color: hairline),
            ),
          ),
          _PathNode('配置的出口', rule['policy'] as String, endpoint: true),
          const SizedBox(height: 15),
          const Divider(height: 1),
          const SizedBox(height: 9),
          Row(
            children: [
              Expanded(
                child: TextButton(
                  onPressed: editable ? () => act('edit') : null,
                  style: TextButton.styleFrom(
                    alignment: Alignment.centerLeft,
                    padding: const EdgeInsets.symmetric(horizontal: 8),
                  ),
                  child: const Text('编辑规则'),
                ),
              ),
              IconButton(
                constraints: const BoxConstraints(minWidth: 40, minHeight: 40),
                tooltip: '上移规则',
                onPressed: editable && index > 0 ? () => act('up') : null,
                icon: const Icon(Icons.arrow_upward_rounded),
              ),
              IconButton(
                constraints: const BoxConstraints(minWidth: 40, minHeight: 40),
                tooltip: '下移规则',
                onPressed: editable && index + 1 < rules.length
                    ? () => act('down')
                    : null,
                icon: const Icon(Icons.arrow_downward_rounded),
              ),
              IconButton(
                constraints: const BoxConstraints(minWidth: 40, minHeight: 40),
                tooltip: '移除规则',
                onPressed: editable ? () => act('remove') : null,
                icon: const Icon(Icons.delete_outline_rounded),
              ),
            ],
          ),
          if (data['running'] == true)
            const Text(
              '停止代理后可修改规则。',
              style: TextStyle(color: gray, fontSize: 12),
            ),
        ],
      ),
    );
  }

  Widget _addresses() => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      _Section(
        title: '代理地址',
        caption: data['running'] == true
            ? '复制地址，填入目标应用的 HTTP 或 SOCKS5 代理设置。本工具不接管系统流量。'
            : '代理未运行。启动后才能在目标应用中使用这些本机地址。',
      ),
      const SizedBox(height: 13),
      if (rows('addresses').isEmpty)
        const _Empty(
          icon: Icons.lan_outlined,
          title: '没有可用入口',
          description: '导入配置并启动 Windows 工作区后，可在这里查看本机代理入口。',
        ),
      for (final address in rows('addresses')) ...[
        _Panel(
          padding: const EdgeInsets.fromLTRB(16, 12, 9, 12),
          child: Row(
            children: [
              _TileIcon(
                address['key'] == null
                    ? Icons.hub_outlined
                    : Icons.apps_rounded,
              ),
              const SizedBox(width: 13),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Tooltip(
                      message: address['key'] as String? ?? '默认入口',
                      child: Text(
                        address['key'] as String? ?? '默认入口',
                        maxLines: 2,
                        overflow: TextOverflow.ellipsis,
                        style: const TextStyle(fontWeight: FontWeight.w700),
                      ),
                    ),
                    Text(
                      address['port'] == 0
                          ? '首次启动时分配'
                          : '127.0.0.1:${address['port']}',
                      style: const TextStyle(color: gray),
                    ),
                  ],
                ),
              ),
              if (address['port'] != 0 && data['running'] == true)
                TextButton(
                  onPressed: () => _copy('127.0.0.1:${address['port']}'),
                  child: const Text('复制地址'),
                ),
              IconButton(
                tooltip: '更改端口',
                onPressed: idle ? () => _port(address) : null,
                icon: const Icon(Icons.settings_outlined),
              ),
            ],
          ),
        ),
        const SizedBox(height: 8),
      ],
    ],
  );

  Widget _connections() {
    final all = rows('records');
    final failures = all.where((item) => item['problem'] != null).toList();
    final shown = onlyFailures ? failures : all;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Section(
          title: '连接记录',
          caption: '${all.length} 条记录 · ${failures.length} 条失败 · 只保存在当前会话',
          action: FilterChip(
            label: const Text('仅失败'),
            selected: onlyFailures,
            onSelected: (value) => setState(() => onlyFailures = value),
          ),
        ),
        const SizedBox(height: 13),
        if (shown.isEmpty)
          _Empty(
            icon: icons[2],
            title: all.isNotEmpty ? '没有失败记录' : '尚无连接记录',
            description: all.isNotEmpty
                ? '当前会话已有连接，未记录到失败。'
                : data['running'] == true
                ? '把本机代理地址填入目标应用后，再从该应用发起连接。'
                : '启动代理并给目标应用配置代理地址后，再发起连接。',
            action: switch ((all.isNotEmpty, data['running'] == true)) {
              (true, _) => TextButton(
                onPressed: () => setState(() => onlyFailures = false),
                child: const Text('查看全部连接'),
              ),
              (false, true) => TextButton(
                onPressed: () => widget.onNavigate(1),
                child: const Text('查看代理地址'),
              ),
              _ => null,
            },
          ),
        for (final item in shown)
          Padding(
            padding: const EdgeInsets.only(bottom: 7),
            child: _Panel(
              padding: const EdgeInsets.fromLTRB(14, 8, 12, 8),
              child: Row(
                children: [
                  _TileIcon(
                    item['problem'] == null
                        ? Icons.check_rounded
                        : Icons.error_outline_rounded,
                    tint: item['problem'] == null ? green : caution,
                  ),
                  const SizedBox(width: 12),
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          item['target'] as String,
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(fontWeight: FontWeight.w700),
                        ),
                        Text(
                          '${item['time']}  ·  ${item['outlet']}',
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(color: gray),
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(width: 5),
                  ConstrainedBox(
                    constraints: const BoxConstraints(maxWidth: 112),
                    child: Tooltip(
                      message: item['problem'] as String? ?? '已连接',
                      child: _Chip(
                        item['problem'] as String? ?? '已连接',
                        warning: item['problem'] != null,
                      ),
                    ),
                  ),
                ],
              ),
            ),
          ),
      ],
    );
  }

  Widget _configuration(bool narrow) {
    final ready = widget.platformNotice == null && data.isNotEmpty;
    final canImport = ready && idle;
    final detected = data['detectedClash'] as Json?;
    final cards = [
      _setting(
        '01',
        'Clash 配置',
        data['profile'] as String? ?? '尚未导入',
        data['issue'] as String? ?? '读取本地配置，不改动原文件。',
        Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            if (ready) ...[
              _Notice(
                detected == null
                    ? '未在 Clash Verge Rev 默认目录检测到当前配置，可以手动选择文件。'
                    : detected['generated'] == true
                    ? '已检测到 Clash Verge Rev 当前生效的合并配置。'
                    : '已检测到 Clash Verge Rev 当前选中的原始配置，不包含合并覆写。',
              ),
              if (detected?['issue'] case final String issue) ...[
                const SizedBox(height: 6),
                _Notice(issue, warning: true),
              ],
              if (data['running'] == true) ...[
                const SizedBox(height: 6),
                const Text(
                  '停止 RoutingStudio 代理后可导入。',
                  style: TextStyle(color: gray),
                ),
              ],
              const SizedBox(height: 10),
            ],
            Wrap(
              spacing: 6,
              runSpacing: 4,
              children: [
                if (detected != null)
                  FilledButton(
                    key: const ValueKey('import-clash'),
                    onPressed: canImport ? () => _perform('importClash') : null,
                    child: const Text('一键导入'),
                  ),
                OutlinedButton(
                  onPressed: canImport
                      ? () => _pick(
                          'profile',
                          const XTypeGroup(
                            label: 'Clash 配置',
                            extensions: ['yaml', 'yml', 'json'],
                          ),
                        )
                      : null,
                  child: const Text('手动选文件'),
                ),
                if (ready)
                  TextButton(
                    key: const ValueKey('detect-clash'),
                    onPressed: canImport ? () => _perform('detectClash') : null,
                    child: const Text('重新检测'),
                  ),
              ],
            ),
          ],
        ),
      ),
      _setting(
        '02',
        'Mihomo 核心',
        data['core'] as String? ?? '尚未选择',
        '选择你信任的 Windows 核心程序。',
        OutlinedButton(
          onPressed: canImport
              ? () => _pick(
                  'core',
                  const XTypeGroup(label: 'Mihomo 程序', extensions: ['exe']),
                )
              : null,
          child: const Text('选择核心'),
        ),
      ),
    ];
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Section(
          title: '工作区配置',
          caption: setupHint,
          action: OutlinedButton(
            onPressed: ready && data['canStart'] == true && !widget.working
                ? () => _perform('validate')
                : null,
            child: const Text('校验配置'),
          ),
        ),
        const SizedBox(height: 13),
        if (narrow)
          Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [cards[0], const SizedBox(height: 10), cards[1]],
          )
        else
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Expanded(child: cards[0]),
              const SizedBox(width: 12),
              Expanded(child: cards[1]),
            ],
          ),
        if (data['uniVpn'] case final Json uniVpn) ...[
          const SizedBox(height: 12),
          _uniVpnSettings(uniVpn, ready && !widget.working),
        ],
        if (data['validated'] == true && data['busy'] != true) ...[
          const SizedBox(height: 12),
          const _Notice('配置校验通过。'),
        ],
      ],
    );
  }

  Widget _uniVpnSettings(Json uniVpn, bool ready) {
    final available = uniVpn['available'] as int;
    final gateways = (uniVpn['gateways'] as List).cast<Json>();
    return _setting(
      '03',
      'UniVPN 站点',
      available == 0
          ? uniVpn['found'] == true
                ? '未找到可导入的站点'
                : '未发现本地 UniVPN 配置'
          : '检测到 $available 个可导入的网关',
      '只保存网关地址和端口。不导入账号、密码或证书，不连接 VPN。',
      Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (uniVpn['incomplete'] == true)
            const _Notice('部分配置无法读取，已跳过；自动导入不会覆盖之前的记录。', warning: true),
          if (uniVpn['saveFailed'] == true)
            const _Notice('自动导入未保存，请检查工作区写入权限。', warning: true),
          Wrap(
            spacing: 6,
            runSpacing: 4,
            children: [
              FilledButton(
                key: const ValueKey('import-univpn'),
                onPressed: ready && available > 0
                    ? () => _perform('importUniVpn')
                    : null,
                child: const Text('导入网关'),
              ),
              TextButton(
                key: const ValueKey('detect-univpn'),
                onPressed: ready ? () => _perform('detectUniVpn') : null,
                child: const Text('重新检测 UniVPN'),
              ),
            ],
          ),
          CheckboxListTile(
            key: const ValueKey('auto-import-univpn'),
            contentPadding: EdgeInsets.zero,
            controlAffinity: ListTileControlAffinity.leading,
            title: const Text('启动时自动导入'),
            value: uniVpn['autoImport'] as bool,
            onChanged: ready
                ? (enabled) =>
                      _perform('setUniVpnAutoImport', {'enabled': enabled})
                : null,
          ),
          if (gateways.isNotEmpty)
            ExpansionTile(
              tilePadding: EdgeInsets.zero,
              title: Text('已保存 ${gateways.length} 个网关'),
              children: [
                for (final gateway in gateways)
                  ListTile(
                    title: SelectableText(
                      '${gateway['host']}  ·  端口 ${gateway['port']}',
                    ),
                  ),
              ],
            ),
        ],
      ),
    );
  }

  Widget _setting(
    String ordinal,
    String title,
    String value,
    String detail,
    Widget actions,
  ) => _Panel(
    padding: const EdgeInsets.all(19),
    child: Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        _Chip(ordinal),
        const SizedBox(height: 11),
        Text(
          title,
          style: const TextStyle(fontSize: 18, fontWeight: FontWeight.w700),
        ),
        const SizedBox(height: 5),
        Tooltip(
          message: value,
          child: Text(value, maxLines: 1, overflow: TextOverflow.ellipsis),
        ),
        const SizedBox(height: 4),
        Text(detail, style: const TextStyle(color: gray)),
        const SizedBox(height: 15),
        actions,
      ],
    ),
  );

  Future<void> _perform(String command, [Json args = const {}]) async {
    final error = await widget.command(command, args);
    if (!mounted) return;
    final feedback =
        error ??
        switch (command) {
          'saveRules' when data['dirty'] != true => '规则已保存。',
          'exportRules' => '脚本已导出。',
          'importClash' when data['issue'] == null && data['warning'] != true =>
            '已导入 Clash 配置，未启动代理。',
          'importUniVpn' => '已保存 UniVPN 网关，未发起连接。',
          _ => null,
        };
    if (feedback != null) _toast(feedback);
  }

  void _toast(String text) => ScaffoldMessenger.of(context)
    ..hideCurrentSnackBar()
    ..showSnackBar(
      SnackBar(content: Text(text), behavior: SnackBarBehavior.floating),
    );

  Future<void> _copy(String address) async {
    await Clipboard.setData(ClipboardData(text: address));
    if (mounted) _toast('已复制 $address');
  }

  Future<void> _pick(String command, XTypeGroup type) async {
    final file = await openFile(acceptedTypeGroups: [type]);
    if (mounted && file != null) await _perform(command, {'value': file.path});
  }

  Future<void> _openRules() =>
      _pick('loadRules', const XTypeGroup(label: '分流规则', extensions: ['json']));
  Future<void> _saveRules() => data['hasRuleFile'] == true
      ? _perform('saveRules')
      : _saveFile('saveRules', 'routing-rules.json', 'json');
  Future<void> _exportRules() =>
      _saveFile('exportRules', 'routing-rules.js', 'js');

  Future<void> _saveFile(String command, String name, String extension) async {
    final file = await getSaveLocation(
      suggestedName: name,
      acceptedTypeGroups: [
        XTypeGroup(label: extension.toUpperCase(), extensions: [extension]),
      ],
    );
    if (mounted && file != null) await _perform(command, {'value': file.path});
  }

  Future<void> _edit(int index) async {
    final entries = rows('rules');
    final changed = await showDialog<bool>(
      context: context,
      builder: (_) => _Editor(
        rule: index == -1 ? null : entries[index],
        options: (data['policies'] as List).cast<String>(),
        submit: (rule) =>
            widget.command('setRule', {'index': index, 'rule': rule}),
      ),
    );
    if (changed == true && mounted) {
      setState(() => selected = index == -1 ? entries.length : index);
    }
  }

  Future<void> _move(int index, int offset) async {
    final destination = index + offset;
    final error = await widget.command('move', {
      'index': index,
      'destination': destination,
    });
    if (!mounted) return;
    if (error == null) {
      setState(() => selected = destination);
    } else {
      _toast(error);
    }
  }

  Future<void> _remove(int index) async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('移除规则？'),
        content: Text('移除「${rows('rules')[index]['target']}」后，流量会继续匹配剩余规则。'),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context),
            child: const Text('取消'),
          ),
          FilledButton(
            style: FilledButton.styleFrom(backgroundColor: caution),
            onPressed: () => Navigator.pop(context, true),
            child: const Text('移除'),
          ),
        ],
      ),
    );
    if (confirmed == true && mounted) {
      await _perform('remove', {'index': index});
    }
  }

  Future<void> _port(Json address) => showDialog<void>(
    context: context,
    builder: (_) => _PortEditor(
      address: address,
      submit: (port) =>
          widget.command('setPort', {'value': address['key'], 'port': port}),
    ),
  );
}
