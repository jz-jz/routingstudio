part of 'studio.dart';

class _Header extends StatelessWidget {
  const _Header({
    required this.page,
    required this.narrow,
    required this.showWorkspaceLabel,
    required this.navigate,
  });
  final int page;
  final bool narrow;
  final bool showWorkspaceLabel;
  final ValueChanged<int> navigate;

  @override
  Widget build(BuildContext context) => DecoratedBox(
    decoration: const BoxDecoration(
      color: surface,
      border: Border(bottom: BorderSide(color: hairline)),
    ),
    child: Padding(
      padding: EdgeInsets.symmetric(horizontal: narrow ? 17 : 34),
      child: SizedBox(
        height: narrow ? 56 : 66,
        child: Row(
          children: [
            const DecoratedBox(
              decoration: BoxDecoration(
                color: accent,
                borderRadius: BorderRadius.all(Radius.circular(9)),
              ),
              child: SizedBox.square(
                dimension: 34,
                child: Icon(
                  Icons.alt_route_rounded,
                  color: Colors.white,
                  size: 22,
                ),
              ),
            ),
            const SizedBox(width: 9),
            const Text(
              'RoutingStudio',
              style: TextStyle(
                fontSize: 18,
                fontWeight: FontWeight.w800,
                letterSpacing: -.5,
              ),
            ),
            if (!narrow) ...[
              const Spacer(),
              for (var index = 0; index < pages.length; index++)
                Padding(
                  padding: const EdgeInsets.only(left: 6),
                  child: Semantics(
                    selected: index == page,
                    child: TextButton.icon(
                      key: ValueKey('nav-$index'),
                      style: TextButton.styleFrom(
                        backgroundColor: index == page
                            ? accentWash
                            : Colors.transparent,
                        foregroundColor: index == page ? accent : gray,
                        padding: const EdgeInsets.symmetric(
                          horizontal: 13,
                          vertical: 10,
                        ),
                        shape: RoundedRectangleBorder(
                          borderRadius: BorderRadius.circular(9),
                        ),
                      ),
                      onPressed: () => navigate(index),
                      icon: Icon(icons[index], size: 16),
                      label: Text(pages[index]),
                    ),
                  ),
                ),
              const Spacer(),
              if (showWorkspaceLabel) const _Chip('本机工作区'),
            ],
          ],
        ),
      ),
    ),
  );
}

class _RuntimeBar extends StatelessWidget {
  const _RuntimeBar({
    required this.narrow,
    required this.running,
    required this.status,
    required this.action,
    this.profile,
    this.addresses,
  });
  final bool narrow;
  final bool running;
  final String status;
  final String? profile;
  final Widget action;
  final VoidCallback? addresses;

  @override
  Widget build(BuildContext context) => DecoratedBox(
    decoration: const BoxDecoration(
      color: surface,
      border: Border(bottom: BorderSide(color: hairline)),
    ),
    child: Padding(
      padding: EdgeInsets.symmetric(horizontal: narrow ? 17 : 34, vertical: 7),
      child: Row(
        children: [
          Container(
            width: 7,
            height: 7,
            decoration: BoxDecoration(
              color: running ? green : gray,
              shape: BoxShape.circle,
            ),
          ),
          const SizedBox(width: 8),
          ConstrainedBox(
            constraints: BoxConstraints(maxWidth: narrow ? 110 : 180),
            child: Semantics(
              liveRegion: true,
              child: Text(
                status,
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(
                  color: running ? green : ink,
                  fontWeight: FontWeight.w700,
                ),
              ),
            ),
          ),
          if (!narrow) ...[
            const SizedBox(width: 14),
            const SizedBox(height: 17, child: VerticalDivider(width: 1)),
          ],
          if (narrow)
            const Spacer()
          else
            Expanded(
              flex: 3,
              child: Padding(
                padding: const EdgeInsets.symmetric(horizontal: 14),
                child: Tooltip(
                  message: profile ?? '尚未导入配置',
                  child: Text(
                    profile ?? '尚未导入配置',
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: const TextStyle(color: gray, fontSize: 12),
                  ),
                ),
              ),
            ),
          if (addresses != null) ...[
            TextButton(onPressed: addresses, child: const Text('代理地址')),
            const SizedBox(width: 4),
          ],
          action,
        ],
      ),
    ),
  );
}

class _RuleList extends StatelessWidget {
  const _RuleList({required this.rows, required this.narrow});
  final List<Widget> rows;
  final bool narrow;

  @override
  Widget build(BuildContext context) => _Panel(
    child: Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        ColoredBox(
          color: paper,
          child: Padding(
            padding: const EdgeInsets.fromLTRB(14, 9, 14, 9),
            child: Row(
              children: [
                const SizedBox(
                  width: 33,
                  child: Text('#', semanticsLabel: '优先级', style: _columnLabel),
                ),
                if (!narrow) const SizedBox(width: 32),
                const Expanded(child: Text('匹配条件', style: _columnLabel)),
                SizedBox(
                  width: narrow ? 80 : 132,
                  child: const Text('出口', style: _columnLabel),
                ),
                const SizedBox(width: 17),
              ],
            ),
          ),
        ),
        for (final row in rows) ...[
          const Divider(height: 1, thickness: 1, color: hairline),
          row,
        ],
      ],
    ),
  );

  static const _columnLabel = TextStyle(
    color: gray,
    fontSize: 12,
    fontWeight: FontWeight.w600,
  );
}

class _Section extends StatelessWidget {
  const _Section({required this.title, required this.caption, this.action});
  final String title;
  final String caption;
  final Widget? action;

  @override
  Widget build(BuildContext context) => Row(
    children: [
      Expanded(
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Semantics(
              header: true,
              child: Text(
                title,
                style: const TextStyle(
                  fontSize: 25,
                  fontWeight: FontWeight.w800,
                  height: 1.25,
                ),
              ),
            ),
            const SizedBox(height: 4),
            Text(caption, style: const TextStyle(color: gray, fontSize: 13)),
          ],
        ),
      ),
      if (action != null) ...[const SizedBox(width: 10), action!],
    ],
  );
}

class _Panel extends StatelessWidget {
  const _Panel({required this.child, this.padding = EdgeInsets.zero});
  final Widget child;
  final EdgeInsets padding;
  @override
  Widget build(BuildContext context) => Material(
    color: surface,
    clipBehavior: Clip.antiAlias,
    shape: RoundedRectangleBorder(
      borderRadius: BorderRadius.circular(12),
      side: const BorderSide(color: hairline),
    ),
    child: Padding(padding: padding, child: child),
  );
}

class _RuleTile extends StatelessWidget {
  const _RuleTile({
    super.key,
    required this.rule,
    required this.index,
    required this.narrow,
    required this.selected,
    required this.onTap,
  });
  final Json rule;
  final int index;
  final bool narrow;
  final bool selected;
  final VoidCallback onTap;
  @override
  Widget build(BuildContext context) {
    final target = rule['target'] as String;
    final policy = rule['policy'] as String;
    final port = rule['port'] as String;
    final kind = rule['kind'] as int;
    return Ink(
      decoration: BoxDecoration(
        color: selected ? accentWash : surface,
        border: Border(
          left: BorderSide(
            color: selected ? accent : Colors.transparent,
            width: 3,
          ),
        ),
      ),
      child: Semantics(
        selected: selected,
        child: InkWell(
          onTap: onTap,
          focusColor: const Color(0xffdce1fc),
          child: Padding(
            padding: const EdgeInsets.fromLTRB(11, 12, 14, 12),
            child: Row(
              children: [
                SizedBox(
                  width: 33,
                  child: Text(
                    '${index + 1}',
                    semanticsLabel: '优先级 ${index + 1}',
                    style: TextStyle(
                      color: selected ? accent : gray,
                      fontSize: 12,
                      fontWeight: FontWeight.w700,
                    ),
                  ),
                ),
                if (!narrow) ...[
                  Icon(
                    [
                      Icons.apps_rounded,
                      Icons.language_rounded,
                      Icons.pin_outlined,
                    ][kind],
                    color: selected ? accent : gray,
                    size: 21,
                  ),
                  const SizedBox(width: 11),
                ],
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        target,
                        overflow: TextOverflow.ellipsis,
                        style: const TextStyle(
                          fontWeight: FontWeight.w700,
                          fontSize: 15,
                        ),
                      ),
                      Text(
                        '${routeKinds[kind]}${port.isEmpty ? '' : ' · 端口 $port'}',
                        overflow: TextOverflow.ellipsis,
                        style: const TextStyle(color: gray, fontSize: 12),
                      ),
                    ],
                  ),
                ),
                SizedBox(
                  width: narrow ? 80 : 132,
                  child: Align(
                    alignment: Alignment.centerLeft,
                    child: Tooltip(message: policy, child: _Chip(policy)),
                  ),
                ),
                Icon(
                  Icons.chevron_right_rounded,
                  size: 17,
                  color: selected ? accent : gray,
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

class _Chip extends StatelessWidget {
  const _Chip(this.label, {this.warning = false});
  final String label;
  final bool warning;
  @override
  Widget build(BuildContext context) => DecoratedBox(
    decoration: BoxDecoration(
      color: warning ? const Color(0xfffae8e3) : const Color(0xffedf0f6),
      borderRadius: BorderRadius.circular(7),
    ),
    child: Padding(
      padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
      child: Text(
        label,
        overflow: TextOverflow.ellipsis,
        maxLines: 1,
        style: TextStyle(
          color: warning ? caution : gray,
          fontSize: 12,
          fontWeight: FontWeight.w700,
        ),
      ),
    ),
  );
}

class _TileIcon extends StatelessWidget {
  const _TileIcon(this.icon, {this.tint = accent});
  final IconData icon;
  final Color tint;
  @override
  Widget build(BuildContext context) => DecoratedBox(
    decoration: BoxDecoration(
      color: tint.withValues(alpha: .09),
      borderRadius: BorderRadius.circular(8),
    ),
    child: SizedBox.square(
      dimension: 36,
      child: Icon(icon, color: tint, size: 19),
    ),
  );
}

class _PathNode extends StatelessWidget {
  const _PathNode(this.label, this.detail, {this.endpoint = false});
  final String label;
  final String detail;
  final bool endpoint;
  @override
  Widget build(BuildContext context) => Row(
    children: [
      Icon(
        endpoint ? Icons.adjust_rounded : Icons.radio_button_unchecked_rounded,
        color: endpoint ? accent : gray,
        size: 18,
      ),
      const SizedBox(width: 9),
      Expanded(
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(label, style: const TextStyle(color: gray, fontSize: 12)),
            SelectableText(
              detail,
              style: const TextStyle(fontWeight: FontWeight.w700),
            ),
          ],
        ),
      ),
    ],
  );
}

class _Notice extends StatelessWidget {
  const _Notice(this.message, {this.warning = false});
  final String message;
  final bool warning;
  @override
  Widget build(BuildContext context) => Semantics(
    liveRegion: true,
    child: DecoratedBox(
      decoration: BoxDecoration(
        color: warning ? const Color(0xfffae8e3) : accentWash,
        borderRadius: BorderRadius.circular(9),
      ),
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
        child: Row(
          children: [
            Icon(
              warning ? Icons.info_outline_rounded : Icons.info_outline_rounded,
              size: 17,
              color: warning ? caution : accent,
            ),
            const SizedBox(width: 8),
            Expanded(
              child: Text(
                message,
                style: TextStyle(color: warning ? caution : ink),
              ),
            ),
          ],
        ),
      ),
    ),
  );
}

class _Empty extends StatelessWidget {
  const _Empty({
    required this.icon,
    required this.title,
    required this.description,
    this.action,
  });
  final IconData icon;
  final String title;
  final String description;
  final Widget? action;
  @override
  Widget build(BuildContext context) => _Panel(
    padding: const EdgeInsets.all(17),
    child: Row(
      children: [
        _TileIcon(icon),
        const SizedBox(width: 12),
        Expanded(
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                title,
                style: const TextStyle(
                  fontWeight: FontWeight.w700,
                  fontSize: 16,
                ),
              ),
              const SizedBox(height: 3),
              Text(description, style: const TextStyle(color: gray)),
              ?action,
            ],
          ),
        ),
      ],
    ),
  );
}

class _Editor extends StatefulWidget {
  const _Editor({this.rule, required this.options, required this.submit});
  final Json? rule;
  final List<String> options;
  final Future<String?> Function(Json) submit;
  @override
  State<_Editor> createState() => _EditorState();
}

class _EditorState extends State<_Editor> {
  late int kind = widget.rule?['kind'] as int? ?? 1;
  late String? policy = widget.rule?['policy'] as String?;
  late final target = TextEditingController(
    text: widget.rule?['target'] as String? ?? '',
  );
  late final port = TextEditingController(
    text: widget.rule?['port'] as String? ?? '',
  );
  bool busy = false;
  String? error;

  @override
  void dispose() {
    target.dispose();
    port.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    insetPadding: const EdgeInsets.symmetric(horizontal: 20, vertical: 18),
    title: Text(widget.rule == null ? '新建规则' : '编辑规则'),
    content: SizedBox(
      width: 405,
      child: SingleChildScrollView(
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            DropdownButtonFormField<int>(
              initialValue: kind,
              isExpanded: true,
              decoration: const InputDecoration(labelText: '匹配方式'),
              items: [
                for (var index = 0; index < routeKinds.length; index++)
                  DropdownMenuItem(
                    value: index,
                    child: Text(routeKinds[index]),
                  ),
              ],
              onChanged: busy
                  ? null
                  : (value) => setState(() {
                      kind = value!;
                      error = null;
                    }),
            ),
            const SizedBox(height: 12),
            TextField(
              controller: target,
              autofocus: true,
              enabled: !busy,
              key: const ValueKey('target'),
              decoration: InputDecoration(
                labelText: const ['应用名称', '域名', 'IP 或 CIDR'][kind],
                helperText: const [
                  '例如 mstsc.exe，需配置专用代理地址',
                  '例如 example.com，包含其子域名',
                  '例如 192.0.2.0/24',
                ][kind],
              ),
            ),
            if (kind == 2) ...[
              const SizedBox(height: 12),
              TextField(
                controller: port,
                enabled: !busy,
                keyboardType: TextInputType.number,
                decoration: const InputDecoration(
                  labelText: '目标端口',
                  hintText: '1–65535',
                ),
              ),
            ],
            const SizedBox(height: 12),
            DropdownButtonFormField<String>(
              initialValue: policy,
              isExpanded: true,
              decoration: const InputDecoration(labelText: '出口'),
              items: [
                for (final option in widget.options)
                  DropdownMenuItem(
                    value: option,
                    child: Text(option, overflow: TextOverflow.ellipsis),
                  ),
              ],
              onChanged: busy
                  ? null
                  : (value) => setState(() {
                      policy = value;
                      error = null;
                    }),
            ),
            if (error != null) ...[
              const SizedBox(height: 10),
              _Notice(error!, warning: true),
            ],
          ],
        ),
      ),
    ),
    actions: [
      TextButton(
        onPressed: busy ? null : () => Navigator.pop(context),
        child: const Text('取消'),
      ),
      FilledButton(onPressed: busy ? null : _submit, child: const Text('应用规则')),
    ],
  );

  Future<void> _submit() async {
    if (policy == null) {
      setState(() => error = '请选择出口。');
      return;
    }
    setState(() => busy = true);
    final failure = await widget.submit({
      'kind': kind,
      'target': target.text,
      'port': port.text,
      'policy': policy,
    });
    if (!mounted) return;
    if (failure == null) {
      Navigator.pop(context, true);
    } else {
      setState(() {
        busy = false;
        error = failure;
      });
    }
  }
}

class _PortEditor extends StatefulWidget {
  const _PortEditor({required this.address, required this.submit});
  final Json address;
  final Future<String?> Function(int) submit;
  @override
  State<_PortEditor> createState() => _PortEditorState();
}

class _PortEditorState extends State<_PortEditor> {
  late final controller = TextEditingController(
    text: widget.address['port'] == 0 ? '' : '${widget.address['port']}',
  );
  String? error;
  bool sending = false;

  @override
  void dispose() {
    controller.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('更改端口'),
    content: TextField(
      controller: controller,
      autofocus: true,
      enabled: !sending,
      keyboardType: TextInputType.number,
      decoration: InputDecoration(
        labelText: widget.address['key'] as String? ?? '默认入口',
        hintText: '1024–65535',
        errorText: error,
      ),
    ),
    actions: [
      TextButton(
        onPressed: sending ? null : () => Navigator.pop(context),
        child: const Text('取消'),
      ),
      FilledButton(
        onPressed: sending ? null : _submit,
        child: const Text('保存端口'),
      ),
    ],
  );

  Future<void> _submit() async {
    final port = int.tryParse(controller.text.trim());
    if (port == null || port < 1024 || port > 65535) {
      setState(() => error = '请输入 1024–65535 的整数。');
      return;
    }
    setState(() => sending = true);
    final failure = await widget.submit(port);
    if (!mounted) return;
    if (failure == null) {
      Navigator.pop(context);
    } else {
      setState(() {
        error = failure;
        sending = false;
      });
    }
  }
}
