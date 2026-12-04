part of 'studio.dart';

const _uniVpnSavedStatus = '已导入·未连接（当前版本不支持UniVPN连接）';

class _UniVpnSettings extends StatelessWidget {
  const _UniVpnSettings({
    required this.data,
    required this.canChange,
    required this.onImport,
    required this.onView,
    required this.onDetect,
    required this.onAutoImport,
  });

  final Json data;
  final bool canChange;
  final VoidCallback onImport;
  final VoidCallback onView;
  final VoidCallback onDetect;
  final ValueChanged<bool> onAutoImport;

  @override
  Widget build(BuildContext context) {
    final saved = (data['gateways'] as List).length;
    final available = data['available'] as int;
    return _Panel(
      padding: const EdgeInsets.fromLTRB(16, 16, 16, 4),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              const RoutingIconTile(Icons.business_outlined),
              const SizedBox(width: 12),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const Text(
                      'UniVPN 站点与账号',
                      style: TextStyle(
                        fontSize: 18,
                        fontWeight: FontWeight.w700,
                      ),
                    ),
                    Text('已保存 $saved 个站点'),
                    Text(
                      saved > 0 ? _uniVpnSavedStatus : '当前版本不支持 UniVPN 连接。',
                      style: const TextStyle(color: gray),
                    ),
                  ],
                ),
              ),
            ],
          ),
          const SizedBox(height: 10),
          Text(
            available > 0
                ? '检测到 $available 个可导入的网关'
                : data['found'] == true
                ? '未找到可导入的站点'
                : '未发现本地 UniVPN 配置',
          ),
          if (data['incomplete'] == true)
            const _Notice('部分配置无法读取，已跳过；自动导入不会覆盖之前的记录。', warning: true),
          if (data['saveFailed'] == true)
            const _Notice('自动导入未保存，请检查工作区写入权限。', warning: true),
          const SizedBox(height: 6),
          Wrap(
            spacing: 6,
            runSpacing: 4,
            children: [
              if (saved > 0)
                FilledButton(
                  key: const ValueKey('view-univpn'),
                  onPressed: onView,
                  child: const Text('查看已保存站点'),
                ),
              FilledButton.tonal(
                key: const ValueKey('import-univpn'),
                onPressed: canChange && available > 0 ? onImport : null,
                child: const Text('导入站点账号'),
              ),
              TextButton(
                key: const ValueKey('detect-univpn'),
                onPressed: canChange ? onDetect : null,
                child: const Text('重新检测 UniVPN'),
              ),
            ],
          ),
          CheckboxListTile(
            key: const ValueKey('auto-import-univpn'),
            contentPadding: EdgeInsets.zero,
            controlAffinity: ListTileControlAffinity.leading,
            title: const Text('启动时自动导入'),
            value: data['autoImport'] as bool,
            onChanged: canChange ? (enabled) => onAutoImport(enabled!) : null,
          ),
        ],
      ),
    );
  }
}

class _SavedUniVpnSites extends StatefulWidget {
  const _SavedUniVpnSites({
    required this.readGateways,
    required this.copy,
    required this.saveUsername,
  });

  final List<Json> Function() readGateways;
  final Future<void> Function(String, String) copy;
  final Future<String?> Function(int, String)? saveUsername;

  @override
  State<_SavedUniVpnSites> createState() => _SavedUniVpnSitesState();
}

class _SavedUniVpnSitesState extends State<_SavedUniVpnSites> {
  Widget _field(String label, String? value) => Row(
    children: [
      Expanded(child: SelectableText('$label：${value ?? '未填写'}')),
      if (value != null)
        IconButton(
          tooltip: '复制$label',
          icon: const Icon(Icons.copy_rounded, size: 16),
          onPressed: () => widget.copy(value, '已复制$label'),
        ),
    ],
  );

  Future<void> _edit(int index, String? username) async {
    final save = widget.saveUsername!;
    final saved = await showDialog<bool>(
      context: context,
      barrierDismissible: false,
      builder: (_) => _UniVpnUsernameEditor(
        username: username,
        submit: (value) => save(index, value),
      ),
    );
    if (saved != true || !mounted) return;
    // 从保存后的桥接快照刷新详情，避免沿用编辑前的值。
    await WidgetsBinding.instance.endOfFrame;
    if (mounted) setState(() {});
  }

  @override
  Widget build(BuildContext context) {
    final gateways = widget.readGateways();
    return AlertDialog(
      scrollable: true,
      insetPadding: const EdgeInsets.symmetric(horizontal: 18, vertical: 18),
      title: Text('已保存的 UniVPN 站点（${gateways.length}）'),
      content: SizedBox(
        width: 500,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const Text(_uniVpnSavedStatus),
            const SizedBox(height: 6),
            const Text('只保存网关、端口和用户名，不导入密码或证书。UniVPN 配置里没有用户名时，可以在这里补填。'),
            for (final (index, gateway) in gateways.indexed) ...[
              const Divider(),
              _field('网关', gateway['host'] as String),
              _field('端口', '${gateway['port']}'),
              _field('用户名', gateway['username'] as String?),
              TextButton(
                key: ValueKey('edit-univpn-$index'),
                onPressed: widget.saveUsername == null
                    ? null
                    : () => _edit(index, gateway['username'] as String?),
                child: Text(gateway['username'] == null ? '补充用户名' : '编辑用户名'),
              ),
            ],
          ],
        ),
      ),
      actions: [
        TextButton(
          onPressed: () => Navigator.pop(context),
          child: const Text('关闭'),
        ),
      ],
    );
  }
}

class _UniVpnUsernameEditor extends StatefulWidget {
  const _UniVpnUsernameEditor({required this.username, required this.submit});
  final String? username;
  final Future<String?> Function(String) submit;

  @override
  State<_UniVpnUsernameEditor> createState() => _UniVpnUsernameEditorState();
}

class _UniVpnUsernameEditorState extends State<_UniVpnUsernameEditor> {
  late final username = TextEditingController(text: widget.username);
  bool saving = false;
  String? error;

  @override
  void dispose() {
    username.dispose();
    super.dispose();
  }

  Future<void> _save() async {
    setState(() => saving = true);
    final failure = await widget.submit(username.text.trim());
    if (!mounted) return;
    if (failure == null) {
      Navigator.pop(context, true);
    } else {
      setState(() {
        saving = false;
        error = failure;
      });
    }
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    scrollable: true,
    title: Text(widget.username == null ? '补充 UniVPN 用户名' : '编辑 UniVPN 用户名'),
    content: Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        TextField(
          key: const ValueKey('univpn-username'),
          controller: username,
          autofocus: true,
          enabled: !saving,
          decoration: const InputDecoration(labelText: '用户名'),
        ),
        const SizedBox(height: 8),
        const Text('留空保存可清空。本地配置没有用户名时，自动导入会保留补填值。'),
        if (error case final message?) ...[
          const SizedBox(height: 8),
          _Notice(message, warning: true),
        ],
      ],
    ),
    actions: [
      TextButton(
        onPressed: saving ? null : () => Navigator.pop(context),
        child: const Text('取消'),
      ),
      FilledButton(
        onPressed: saving ? null : _save,
        child: const Text('保存用户名'),
      ),
    ],
  );
}
