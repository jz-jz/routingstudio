part of 'studio.dart';

class _ImportedClashRules extends StatefulWidget {
  const _ImportedClashRules({
    super.key,
    required this.ruleCount,
    required this.disabledCount,
    required this.preview,
    required this.readPage,
    required this.aliases,
    required this.canEdit,
    required this.running,
    this.setEnabled,
  });

  final int ruleCount;
  final int disabledCount;
  final List<Json> preview;
  final Future<List<Json>> Function(int)? readPage;
  final Map<String, String> aliases;
  final bool canEdit;
  final bool running;
  final Future<String?> Function(int, bool)? setEnabled;

  @override
  State<_ImportedClashRules> createState() => _ImportedClashRulesState();
}

class _ImportedClashRulesState extends State<_ImportedClashRules> {
  static const _pageSize = 50;
  int _offset = 0;
  late Future<List<Json>>? _page = widget.readPage?.call(_offset);
  final _changes = <int, bool>{};
  int? _updating;
  String? _issue;

  void _navigate(int offset) {
    setState(() {
      _offset = offset;
      _page = widget.readPage?.call(offset);
      _issue = null;
    });
  }

  Future<void> _setEnabled(int index, bool enabled) async {
    if (_updating != null) return;
    setState(() {
      _updating = index;
      _issue = null;
    });
    final issue = await widget.setEnabled!(index, enabled);
    if (!mounted) return;
    setState(() {
      _updating = null;
      _issue = issue;
      if (issue == null) _changes[index] = enabled;
    });
  }

  @override
  Widget build(BuildContext context) {
    final end = math.min(_offset + _pageSize, widget.ruleCount);
    return _Panel(
      padding: const EdgeInsets.fromLTRB(14, 12, 14, 10),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Text(
            'Clash 原规则 · ${widget.ruleCount} 条 · ${widget.disabledCount} 条停用',
            style: Theme.of(context).textTheme.titleSmall,
          ),
          const SizedBox(height: 4),
          Text(
            widget.setEnabled == null
                ? '按导入顺序显示。'
                : widget.running
                ? '自定义规则优先。切换后保存并应用，对新连接生效。'
                : '自定义规则优先。切换后保存，下次启动生效。',
            style: Theme.of(context).textTheme.bodySmall?.copyWith(color: gray),
          ),
          if (widget.readPage != null && widget.ruleCount > _pageSize)
            Align(
              alignment: Alignment.centerRight,
              child: Wrap(
                crossAxisAlignment: WrapCrossAlignment.center,
                spacing: 2,
                children: [
                  Text('${_offset + 1}–$end / ${widget.ruleCount}'),
                  IconButton(
                    tooltip: '上一页',
                    onPressed: _updating == null && _offset > 0
                        ? () => _navigate(_offset - _pageSize)
                        : null,
                    icon: const Icon(Icons.chevron_left_rounded),
                  ),
                  IconButton(
                    tooltip: '下一页',
                    onPressed: _updating == null && end < widget.ruleCount
                        ? () => _navigate(_offset + _pageSize)
                        : null,
                    icon: const Icon(Icons.chevron_right_rounded),
                  ),
                ],
              ),
            ),
          const SizedBox(height: 6),
          if (_issue case final issue?) _Notice(issue, warning: true),
          if (_page == null)
            _rows(widget.preview)
          else
            FutureBuilder<List<Json>>(
              future: _page,
              builder: (context, snapshot) {
                if (snapshot.connectionState != ConnectionState.done) {
                  return const Padding(
                    padding: EdgeInsets.symmetric(vertical: 14),
                    child: LinearProgressIndicator(semanticsLabel: '正在读取导入规则'),
                  );
                }
                if (snapshot.hasError) {
                  return Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      _Notice(switch (snapshot.error) {
                        BridgeFailure(:final message) => message,
                        _ => '无法读取这一页导入规则。',
                      }, warning: true),
                      TextButton(
                        onPressed: () => _navigate(_offset),
                        child: const Text('重试读取'),
                      ),
                    ],
                  );
                }
                return _rows(snapshot.requireData);
              },
            ),
        ],
      ),
    );
  }

  Widget _rows(List<Json> rules) => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      for (final rule in rules) ...[
        const Divider(height: 1, thickness: 1),
        Padding(
          padding: const EdgeInsets.symmetric(vertical: 3),
          child: _row(rule),
        ),
      ],
    ],
  );

  Widget _row(Json rule) {
    final index = rule['index'] as int;
    final enabled = _changes[index] ?? rule['enabled'] != false;
    final alias = widget.aliases[rule['policy']];
    return Row(
      children: [
        Expanded(
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              SelectableText(
                '${index + 1}. ${rule['text']}',
                style: TextStyle(color: enabled ? ink : gray),
              ),
              if (alias != null)
                Text(
                  '出口：$alias（原名：${rule['policy']}）',
                  style: const TextStyle(color: gray),
                ),
              if (!enabled) const Text('已停用', style: TextStyle(color: gray)),
            ],
          ),
        ),
        if (widget.setEnabled != null)
          RoutingSwitch(
            key: ValueKey('imported-rule-enabled-$index'),
            label: '第 ${index + 1} 条 Clash 规则',
            tooltip: enabled ? '停用规则' : '启用规则',
            value: enabled,
            updating: _updating == index,
            onChanged: widget.canEdit && _updating == null
                ? (value) => _setEnabled(index, value)
                : null,
          ),
      ],
    );
  }
}

String _builtInOutlet(String policy) => switch (policy) {
  'DIRECT' => '直连 · DIRECT',
  'REJECT' => '拒绝 · REJECT',
  _ => policy,
};

String _uniVpnAddress(Json gateway) => '${gateway['host']}:${gateway['port']}';

String _uniVpnOutletName(Json gateway) =>
    'UniVPN · ${gateway['username'] ?? _uniVpnAddress(gateway)}';

String _uniVpnOutletStatus(Json gateway) =>
    switch ((gateway['connection'] as Json?)?['status']) {
      'armed' => '按需待命',
      'connecting' => '正在认证',
      'waitingOtp' => '等待验证码',
      'authenticated' => '已认证',
      'disconnecting' => '正在断开',
      'failed' => '认证失败',
      _ => gateway['username'] == null ? '待填写用户名' : '未认证',
    };

bool _uniVpnCertificatePending(Json gateway) => switch (gateway['connection']) {
  {'status': 'failed', 'certificateIssue': final String _} => true,
  _ => false,
};

String _uniVpnCertificateIssue(Json gateway) =>
    switch (gateway['connection']?['certificateIssue']) {
      'TimeInvalid' => '证书已过期或尚未生效，请核对系统时间并联系网关管理员。',
      'PinMismatch' => '证书与已固定的指纹不同，请重新核对网关身份。',
      'NameMismatch' => 'TLS 服务名与证书不匹配，请检查认证设置。',
      _ => '网关证书尚未确认，请核对完整 SHA-256 指纹。',
    };

class _OutletLabel extends StatelessWidget {
  const _OutletLabel(
    this.policy, {
    this.alias,
    this.builtInLabel,
    this.isDefault = false,
    this.uniVpn,
  });

  final String policy;
  final String? alias;
  final String? builtInLabel;
  final bool isDefault;
  final Json? uniVpn;

  @override
  Widget build(BuildContext context) {
    final gateway = uniVpn;
    final name =
        alias ??
        (gateway == null ? builtInLabel ?? policy : _uniVpnOutletName(gateway));
    return Tooltip(
      message: gateway == null
          ? (name == policy ? policy : '$name\n原名：$policy')
          : '$name\n${_uniVpnOutletStatus(gateway)} · ${_uniVpnAddress(gateway)}',
      child: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(
            isDefault ? '默认：首项（$name）' : name,
            maxLines: 1,
            overflow: TextOverflow.ellipsis,
          ),
          if (gateway != null)
            Text(
              '${_uniVpnOutletStatus(gateway)} · ${_uniVpnAddress(gateway)}',
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: Theme.of(
                context,
              ).textTheme.bodySmall?.copyWith(color: gray),
            ),
        ],
      ),
    );
  }
}

class _UniVpnOutletNotice extends StatelessWidget {
  const _UniVpnOutletNotice({
    required this.gateway,
    required this.manualCapture,
    required this.onAccounts,
  });

  final Json gateway;
  final bool manualCapture;
  final VoidCallback onAccounts;

  @override
  Widget build(BuildContext context) {
    final status = _uniVpnOutletStatus(gateway);
    final certificatePending = _uniVpnCertificatePending(gateway);
    final detail = switch (status) {
      _ when manualCapture => '切换到系统分流（TUN）后才能使用此出口。仅本地入口下命中会失败。',
      '已认证' when !certificatePending => null,
      '按需待命' => '命中后发起认证，认证成功才转发。',
      '待填写用户名' => '可以先保存出口，使用前请填写用户名并完成认证。',
      '认证失败' when certificatePending =>
        '此出口的连接已暂停。${_uniVpnCertificateIssue(gateway)}',
      _ => '命中此出口需要认证。认证失败时连接会报错。',
    };
    if (detail == null) return const SizedBox.shrink();
    return Padding(
      padding: const EdgeInsets.only(top: 8),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text('$status · $detail', style: const TextStyle(color: gray)),
          TextButton(
            onPressed: onAccounts,
            child: Text(certificatePending ? '核对网关证书' : '管理 UniVPN 认证'),
          ),
        ],
      ),
    );
  }
}

class _PolicyAliasesDialog extends StatefulWidget {
  const _PolicyAliasesDialog({
    required this.policies,
    required this.aliases,
    required this.uniVpnOutlets,
    required this.submit,
  });

  final List<String> policies;
  final Map<String, String> aliases;
  final Map<String, Json> uniVpnOutlets;
  final Future<String?> Function(String, String) submit;

  @override
  State<_PolicyAliasesDialog> createState() => _PolicyAliasesDialogState();
}

class _PolicyAliasesDialogState extends State<_PolicyAliasesDialog> {
  late final _aliases = Map<String, String>.of(widget.aliases);
  String _query = '';

  Future<void> _edit(String policy) async {
    final alias = await showDialog<String>(
      context: context,
      builder: (_) => _PolicyAliasEditor(
        policy: policy,
        alias: _aliases[policy],
        submit: (value) => widget.submit(policy, value),
      ),
    );
    if (alias == null || !mounted) return;
    setState(() {
      if (alias.isEmpty) {
        _aliases.remove(policy);
      } else {
        _aliases[policy] = alias;
      }
    });
  }

  @override
  Widget build(BuildContext context) {
    final shown = widget.policies
        .where(
          (policy) =>
              policy.toLowerCase().contains(_query) ||
              (_aliases[policy]?.toLowerCase().contains(_query) ?? false),
        )
        .toList();
    return AlertDialog(
      title: const Text('出口名称'),
      content: SizedBox(
        width: 540,
        height: 365,
        child: Column(
          children: [
            TextField(
              decoration: const InputDecoration(
                labelText: '搜索原名或别名',
                prefixIcon: Icon(Icons.search_rounded),
              ),
              onChanged: (value) =>
                  setState(() => _query = value.trim().toLowerCase()),
            ),
            const SizedBox(height: 8),
            Expanded(
              child: shown.isEmpty
                  ? const Center(child: Text('没有符合搜索条件的出口。'))
                  : ListView.builder(
                      itemCount: shown.length,
                      itemBuilder: (_, index) {
                        final policy = shown[index];
                        final alias = _aliases[policy];
                        return ListTile(
                          key: ValueKey('rename-policy-$policy'),
                          title: _OutletLabel(
                            policy,
                            alias: alias,
                            uniVpn: widget.uniVpnOutlets[policy],
                          ),
                          subtitle: alias == null
                              ? null
                              : Text(
                                  '原名：$policy',
                                  maxLines: 1,
                                  overflow: TextOverflow.ellipsis,
                                ),
                          trailing: const Icon(Icons.edit_outlined, size: 19),
                          onTap: () => _edit(policy),
                        );
                      },
                    ),
            ),
          ],
        ),
      ),
      actions: [
        TextButton(
          onPressed: () => Navigator.of(context).pop(),
          child: const Text('关闭'),
        ),
      ],
    );
  }
}

class _PolicyAliasEditor extends StatefulWidget {
  const _PolicyAliasEditor({
    required this.policy,
    required this.alias,
    required this.submit,
  });

  final String policy;
  final String? alias;
  final Future<String?> Function(String) submit;

  @override
  State<_PolicyAliasEditor> createState() => _PolicyAliasEditorState();
}

class _PolicyAliasEditorState extends State<_PolicyAliasEditor> {
  late final _name = TextEditingController(text: widget.alias ?? '');
  bool _saving = false;
  String? _issue;

  @override
  void dispose() {
    _name.dispose();
    super.dispose();
  }

  Future<void> _save(String input) async {
    final name = input.trim();
    final alias = name == widget.policy ? '' : name;
    setState(() {
      _saving = true;
      _issue = null;
    });
    final issue = await widget.submit(alias);
    if (!mounted) return;
    if (issue == null) {
      Navigator.of(context).pop(alias);
    } else {
      setState(() {
        _saving = false;
        _issue = issue;
      });
    }
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('编辑出口别名'),
    content: SizedBox(
      width: 400,
      child: SingleChildScrollView(
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          mainAxisSize: MainAxisSize.min,
          children: [
            SelectableText('原名：${widget.policy}'),
            const SizedBox(height: 10),
            TextField(
              key: const ValueKey('policy-alias'),
              controller: _name,
              autofocus: true,
              enabled: !_saving,
              maxLength: 128,
              decoration: InputDecoration(
                labelText: '显示别名',
                helperText: '留空显示原名。保存后立即更新显示。',
                errorText: _issue,
                errorMaxLines: 2,
              ),
              onSubmitted: _save,
            ),
          ],
        ),
      ),
    ),
    actions: [
      if (widget.alias != null)
        TextButton(
          onPressed: _saving ? null : () => _save(''),
          child: const Text('恢复原名'),
        ),
      TextButton(
        onPressed: _saving ? null : () => Navigator.of(context).pop(),
        child: const Text('取消'),
      ),
      FilledButton(
        onPressed: _saving ? null : () => _save(_name.text),
        child: const Text('保存别名'),
      ),
    ],
  );
}

class _Header extends StatelessWidget {
  const _Header({
    required this.page,
    required this.narrow,
    required this.navigate,
    required this.running,
  });
  final int page;
  final bool narrow;
  final ValueChanged<int> navigate;
  final bool? running;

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
            const Expanded(
              flex: 2,
              child: WindowDragRegion(
                child: Align(
                  alignment: Alignment.centerLeft,
                  child: RoutingBrand(),
                ),
              ),
            ),
            if (!narrow) ...[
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
              const Expanded(child: WindowDragRegion(child: SizedBox.expand())),
            ],
            WindowCaptionButtons(running: running),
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
    this.issue,
  });
  final bool narrow;
  final bool running;
  final String status;
  final String? profile;
  final Widget action;
  final VoidCallback? addresses;
  final String? issue;

  @override
  Widget build(BuildContext context) {
    final stacked = narrow && MediaQuery.textScalerOf(context).scale(14) > 18;
    final indicator = Container(
      width: 7,
      height: 7,
      decoration: BoxDecoration(
        color: issue != null ? caution : (running ? green : gray),
        shape: BoxShape.circle,
      ),
    );
    final label = Semantics(
      liveRegion: true,
      child: Text(
        status,
        maxLines: 2,
        overflow: TextOverflow.ellipsis,
        style: TextStyle(
          color: issue != null ? caution : (running ? green : ink),
          fontWeight: FontWeight.w700,
        ),
      ),
    );
    return DecoratedBox(
      decoration: const BoxDecoration(
        color: surface,
        border: Border(bottom: BorderSide(color: hairline)),
      ),
      child: Padding(
        padding: EdgeInsets.symmetric(
          horizontal: narrow ? 17 : 34,
          vertical: 7,
        ),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            if (stacked)
              Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Row(
                    children: [
                      indicator,
                      const SizedBox(width: 8),
                      Expanded(child: label),
                    ],
                  ),
                  const SizedBox(height: 6),
                  Align(alignment: Alignment.centerRight, child: action),
                ],
              )
            else
              Row(
                children: [
                  indicator,
                  const SizedBox(width: 8),
                  ConstrainedBox(
                    constraints: BoxConstraints(maxWidth: narrow ? 110 : 180),
                    child: label,
                  ),
                  if (!narrow) ...[
                    const SizedBox(width: 14),
                    const SizedBox(
                      height: 17,
                      child: VerticalDivider(width: 1),
                    ),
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
            if (issue case final message?) ...[
              const SizedBox(height: 6),
              _Notice(message, warning: true),
            ],
          ],
        ),
      ),
    );
  }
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
                const SizedBox(
                  width: 56,
                  child: Text(
                    '启用',
                    textAlign: TextAlign.center,
                    style: _columnLabel,
                  ),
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
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, constraints) {
      final stacked = constraints.maxWidth < 560;
      final heading = Semantics(
        header: true,
        child: Text(
          title,
          style: const TextStyle(
            fontSize: 25,
            fontWeight: FontWeight.w800,
            height: 1.25,
          ),
        ),
      );
      return Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          if (stacked || action == null)
            heading
          else
            Row(
              children: [
                Expanded(child: heading),
                const SizedBox(width: 10),
                action!,
              ],
            ),
          const SizedBox(height: 4),
          Text(caption, style: const TextStyle(color: gray, fontSize: 13)),
          if (stacked && action != null) ...[
            const SizedBox(height: 10),
            Align(alignment: Alignment.centerLeft, child: action!),
          ],
        ],
      );
    },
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
    required this.alias,
    required this.uniVpn,
    required this.index,
    required this.narrow,
    required this.selected,
    required this.updating,
    required this.onTap,
    required this.onEnabled,
  });
  final Json rule;
  final String? alias;
  final Json? uniVpn;
  final int index;
  final bool narrow;
  final bool selected;
  final bool updating;
  final VoidCallback onTap;
  final ValueChanged<bool>? onEnabled;
  @override
  Widget build(BuildContext context) {
    final target = rule['target'] as String;
    final policy = rule['policy'] as String;
    final port = rule['port'] as String;
    final kind = rule['kind'] as int;
    final enabled = rule['enabled'] != false;
    final gateway = uniVpn;
    final label =
        alias ?? (gateway == null ? policy : _uniVpnOutletName(gateway));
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
            padding: const EdgeInsets.fromLTRB(11, 4, 14, 4),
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
                        style: TextStyle(
                          color: enabled ? ink : gray,
                          fontWeight: FontWeight.w700,
                          fontSize: 15,
                        ),
                      ),
                      Text(
                        '${kind == 2 ? 'IP 地址' : routeKinds[kind]}${port.isEmpty ? '' : ' · 端口 $port'}${enabled ? '' : ' · 已停用'}',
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
                    child: Tooltip(
                      message: gateway != null
                          ? '$label\n${_uniVpnOutletStatus(gateway)} · ${_uniVpnAddress(gateway)}'
                          : label == policy
                          ? policy
                          : '$label\n原名：$policy',
                      child: _Chip(label),
                    ),
                  ),
                ),
                RoutingSwitch(
                  key: ValueKey('rule-enabled-$index'),
                  tooltip: enabled ? '停用规则' : '启用规则',
                  label: '$target 规则',
                  value: enabled,
                  updating: updating,
                  onChanged: onEnabled,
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
  const _PathNode(
    this.label,
    this.detail, {
    this.endpoint = false,
    this.original,
  });
  final String label;
  final String detail;
  final bool endpoint;
  final String? original;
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
            if (original case final name?)
              SelectableText(
                '原名：$name',
                style: const TextStyle(color: gray, fontSize: 12),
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
              warning
                  ? Icons.error_outline_rounded
                  : Icons.info_outline_rounded,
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

class _HelpDetails extends StatelessWidget {
  const _HelpDetails({required this.title, required this.message});
  final String title;
  final String message;

  @override
  Widget build(BuildContext context) => ExpansionTile(
    key: PageStorageKey(title),
    tilePadding: EdgeInsets.zero,
    childrenPadding: const EdgeInsets.only(left: 32, bottom: 8),
    controlAffinity: ListTileControlAffinity.leading,
    expandedCrossAxisAlignment: CrossAxisAlignment.stretch,
    minTileHeight: 36,
    shape: const Border(),
    collapsedShape: const Border(),
    iconColor: accent,
    collapsedIconColor: gray,
    title: Text(title, style: const TextStyle(fontSize: 13, color: gray)),
    children: [
      Text(message, style: const TextStyle(fontSize: 13, color: gray)),
    ],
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
  const _Editor({
    this.rule,
    required this.readOutlets,
    required this.aliases,
    required this.manualCapture,
    required this.onAccounts,
    required this.submit,
    this.initialKind = 1,
    this.readApplications,
    this.initialTarget,
    this.quick = false,
  });
  final Json? rule;
  final ({List<String> policies, Map<String, Json> gateways}) Function()
  readOutlets;
  final Map<String, String> aliases;
  final bool manualCapture;
  final Future<void> Function() onAccounts;
  final Future<String?> Function(Json) submit;
  final int initialKind;
  final Future<List<Json>> Function()? readApplications;
  final String? initialTarget;
  final bool quick;
  @override
  State<_Editor> createState() => _EditorState();
}

class _EditorState extends State<_Editor> {
  late int kind = widget.rule?['kind'] as int? ?? widget.initialKind;
  late String? policy = widget.rule?['policy'] as String?;
  late final target = TextEditingController(
    text: widget.rule?['target'] as String? ?? widget.initialTarget ?? '',
  );
  late final port = TextEditingController(
    text: widget.rule?['port'] as String? ?? '',
  );
  bool busy = false;
  String? error;
  late var _outlets = widget.readOutlets();
  List<String> get options => [
    ..._outlets.policies,
    if (policy case final String selected
        when !_outlets.policies.contains(selected))
      selected,
  ];

  Future<void> _manageAccounts() async {
    await widget.onAccounts();
    if (!mounted) return;
    setState(() {
      _outlets = widget.readOutlets();
      if (policy != null && !_outlets.policies.contains(policy)) {
        error = '所选账号已变化，请重新选择出口。';
      }
    });
  }

  @override
  void dispose() {
    target.dispose();
    port.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    insetPadding: const EdgeInsets.symmetric(horizontal: 20, vertical: 18),
    title: Text(
      widget.quick
          ? '快捷分流'
          : widget.rule == null
          ? '新建规则'
          : '编辑规则',
    ),
    content: SizedBox(
      width: 405,
      child: SingleChildScrollView(
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            if (widget.quick) ...[
              const Text('此条件将优先于已有规则。运行时对新连接生效，已有连接保持原出口；未运行时下次启动生效。'),
              const SizedBox(height: 12),
            ],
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
              onChanged: busy || widget.quick
                  ? null
                  : (value) => setState(() {
                      kind = value!;
                      error = null;
                    }),
            ),
            const SizedBox(height: 12),
            if (kind == 0 && !widget.quick) ...[
              OutlinedButton.icon(
                onPressed: busy ? null : _chooseApplication,
                icon: const Icon(Icons.apps_rounded),
                label: const Text('从应用列表选择'),
              ),
              const SizedBox(height: 8),
            ],
            TextField(
              controller: target,
              autofocus: !widget.quick,
              readOnly: widget.quick,
              enabled: !busy,
              key: const ValueKey('target'),
              decoration: InputDecoration(
                labelText: const ['应用进程', '域名', 'IP 或 CIDR'][kind],
                helperText: const [
                  '匹配该进程及可验证子进程；系统分流启用后对新连接生效。',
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
              key: const ValueKey('rule-outlet'),
              initialValue: policy,
              isExpanded: true,
              isDense: false,
              itemHeight: null,
              decoration: const InputDecoration(labelText: '出口'),
              items: [
                for (final option in options)
                  DropdownMenuItem(
                    value: option,
                    child: _OutletLabel(
                      option,
                      alias: widget.aliases[option],
                      builtInLabel: _builtInOutlet(option),
                      uniVpn: _outlets.gateways[option],
                    ),
                  ),
              ],
              onChanged: busy
                  ? null
                  : (value) => setState(() {
                      policy = value;
                      error = null;
                    }),
            ),
            if (_outlets.gateways[policy] case final Json gateway)
              _UniVpnOutletNotice(
                gateway: gateway,
                manualCapture: widget.manualCapture,
                onAccounts: _manageAccounts,
              ),
            if (widget.rule?['enabled'] == false)
              const Padding(
                padding: EdgeInsets.only(top: 10),
                child: Text('此规则已停用，保存修改后仍保持停用。'),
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
      FilledButton(
        onPressed: busy ? null : _submit,
        child: Text(
          widget.quick
              ? '保存并应用'
              : widget.rule == null
              ? '添加规则'
              : '保存修改',
        ),
      ),
    ],
  );

  Future<void> _chooseApplication() async {
    final executable = await showDialog<String>(
      context: context,
      builder: (_) => _ApplicationPicker(read: widget.readApplications),
    );
    if (mounted && executable != null) {
      setState(() {
        target.text = executable;
        error = null;
      });
    }
  }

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
