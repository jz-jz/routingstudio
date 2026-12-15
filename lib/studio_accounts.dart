part of 'studio.dart';

const _uniVpnSavedStatus = '网关未连接';
typedef _UniVpnConnect =
    Future<String?> Function(
      int index,
      String secret,
      String domain,
      String tlsName,
      bool onDemand,
    );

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
  final Future<void> Function(bool) onAutoImport;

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
                    const Text(
                      '导入后可在分流规则和默认出口中选择账号。认证只影响使用该账号的连接。',
                      style: TextStyle(color: gray),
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
          RoutingSwitchTile(
            key: const ValueKey('auto-import-univpn'),
            title: const Text('启动时自动导入'),
            value: data['autoImport'] as bool,
            onChanged: canChange ? onAutoImport : null,
          ),
        ],
      ),
    );
  }
}

class _SavedUniVpnSites extends StatefulWidget {
  const _SavedUniVpnSites({
    required this.copy,
    required this.saveUsername,
    this.readGateways,
    this.inspect,
    this.trust,
    this.connect,
    this.credentialCommand,
    this.disconnect,
    this.submitOtp,
    this.systemCaptureActive = false,
  });

  final List<Json> Function()? readGateways;
  final Future<String?> Function(int index)? inspect;
  final Future<String?> Function(int index, String sha256)? trust;
  final _UniVpnConnect? connect;
  final StudioCommand? credentialCommand;
  final Future<String?> Function(int index)? disconnect;
  final Future<String?> Function(int index, String code)? submitOtp;
  final bool systemCaptureActive;
  final Future<void> Function(String, String) copy;
  final Future<String?> Function(int, String)? saveUsername;

  @override
  State<_SavedUniVpnSites> createState() => _SavedUniVpnSitesState();
}

class _SavedUniVpnSitesState extends State<_SavedUniVpnSites> {
  late List<Json> _gateways;
  VoidCallback? _stopRefreshing;
  int _snapshotVersion = 0;

  @override
  void initState() {
    super.initState();
    _gateways = widget.readGateways?.call() ?? const [];
    if (widget.readGateways != null) {
      // 只读取主界面已取得的快照，不发起额外请求。
      final updates = Stream<void>.periodic(const Duration(seconds: 1)).listen(
        (_) => setState(() {
          _gateways = widget.readGateways!.call();
          _snapshotVersion++;
        }),
      );
      _stopRefreshing = () => updates.cancel();
    }
  }

  @override
  void dispose() {
    _stopRefreshing?.call();
    super.dispose();
  }

  Future<void> _edit(int index, Json gateway) async {
    final save = widget.saveUsername!;
    final username = await showDialog<String>(
      context: context,
      barrierDismissible: false,
      builder: (_) => _UniVpnUsernameEditor(
        username: gateway['username'] as String?,
        submit: (value) => save(index, value),
      ),
    );
    if (!mounted || username == null || index >= _gateways.length) return;
    final latest = _gateways[index];
    if (latest['host'] != gateway['host'] ||
        latest['port'] != gateway['port']) {
      return;
    }
    setState(() {
      _gateways = [..._gateways]
        ..[index] = {...latest, 'username': username.isEmpty ? null : username};
    });
  }

  @override
  Widget build(BuildContext context) {
    return AlertDialog(
      scrollable: true,
      insetPadding: const EdgeInsets.symmetric(horizontal: 18, vertical: 18),
      titlePadding: const EdgeInsets.fromLTRB(16, 16, 16, 8),
      contentPadding: const EdgeInsets.fromLTRB(16, 0, 16, 12),
      title: Text('已保存的 UniVPN 站点（${_gateways.length}）'),
      content: SizedBox(
        width: 500,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            _Notice(
              widget.systemCaptureActive
                  ? '系统流量接入：已启用，按当前分流规则选择出口。'
                  : '系统流量接入：未启用。认证成功只表示网关隧道已建立。',
            ),
            const SizedBox(height: 6),
            for (final (index, gateway) in _gateways.indexed) ...[
              const Divider(),
              _SavedUniVpnGateway(
                key: ValueKey((
                  index,
                  gateway['host'],
                  gateway['port'],
                  gateway['username'],
                )),
                index: index,
                gateway: gateway,
                snapshotVersion: _snapshotVersion,
                copy: widget.copy,
                edit: widget.saveUsername == null
                    ? null
                    : () => _edit(index, gateway),
                inspect: widget.inspect,
                trust: widget.trust,
                connect: widget.connect,
                credentialCommand: widget.credentialCommand,
                disconnect: widget.disconnect,
                submitOtp: widget.submitOtp,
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

class _SavedUniVpnGateway extends StatefulWidget {
  const _SavedUniVpnGateway({
    super.key,
    required this.index,
    required this.gateway,
    required this.snapshotVersion,
    required this.copy,
    this.edit,
    this.inspect,
    this.trust,
    this.connect,
    this.credentialCommand,
    this.disconnect,
    this.submitOtp,
  });

  final int index;
  final Json gateway;
  final int snapshotVersion;
  final Future<void> Function(String, String) copy;
  final VoidCallback? edit;
  final Future<String?> Function(int index)? inspect;
  final Future<String?> Function(int index, String sha256)? trust;
  final _UniVpnConnect? connect;
  final StudioCommand? credentialCommand;
  final Future<String?> Function(int)? disconnect;
  final Future<String?> Function(int, String)? submitOtp;

  @override
  State<_SavedUniVpnGateway> createState() => _SavedUniVpnGatewayState();
}

class _SavedUniVpnGatewayState extends State<_SavedUniVpnGateway> {
  final _secret = TextEditingController();
  final _domain = TextEditingController();
  final _tlsName = TextEditingController();
  final _otp = TextEditingController();
  bool _showCredentials = false;
  bool _onDemand = false;
  bool _rememberPassword = true;
  bool _replacePassword = false;
  bool _showIdentity = false;
  bool _confirmingTrust = false;
  String? _pendingStatus;
  bool _awaitingSnapshot = false;
  String? _error;

  Json? get _connection => widget.gateway['connection'] as Json?;
  Json? get _credential => widget.gateway['credential'] as Json?;
  List<Json> get _savedPasswords =>
      (_credential?['saved'] as List? ?? const []).cast<Json>();
  String? get _gatewayId => widget.credentialCommand == null
      ? null
      : _credential?['gatewayId'] as String?;
  Json? get _savedScope => _savedPasswords
      .where(
        (scope) =>
            scope['domain'] == _domain.text.trim() &&
            scope['tlsName'] == _tlsName.text.trim().toLowerCase(),
      )
      .firstOrNull;
  bool get _scopeHasPassword => _savedScope != null;
  bool get _useSavedPassword =>
      _gatewayId != null &&
      _scopeHasPassword &&
      !_replacePassword &&
      _secret.text.isEmpty;
  String? get _status => _connection?['status'] as String?;
  bool get _authenticated => _connection?['authenticated'] == true;
  bool get _needsOtp => _connection?['needsOtp'] == true;
  bool get _onDemandActive =>
      _status == 'armed' || _connection?['onDemand'] == true;
  bool get _checkingServer => widget.gateway['checkingServer'] == true;
  Json? get _identity => widget.gateway['serverIdentity'] as Json?;
  String? get _fingerprint => _identity?['certificateSha256'] as String?;
  String? get _pin => widget.gateway['certificateSha256'] as String?;
  bool get _certificateFailure => _connection?['certificateIssue'] != null;
  bool get _canCorrectTlsName =>
      _connection?['certificateIssue'] == 'NameMismatch';
  bool get _certificateNeedsTrust {
    final fingerprint = _fingerprint;
    final pin = _pin;
    if (fingerprint == null) return false;
    if (pin == null) return _identity?['certificateTrusted'] != true;
    return pin.toUpperCase() != fingerprint.toUpperCase();
  }

  bool get _canTrustCertificate =>
      _certificateNeedsTrust &&
      _identity?['error'] == null &&
      _identity?['protocol'] != null;
  bool get _canStart =>
      !_authenticated &&
      !_needsOtp &&
      switch (_status) {
        null || 'disconnected' || 'failed' => true,
        _ => false,
      };

  @override
  void didUpdateWidget(covariant _SavedUniVpnGateway oldWidget) {
    super.didUpdateWidget(oldWidget);
    final previous = oldWidget.gateway['connection'] as Json?;
    if (previous?['status'] != _status) _error = null;
    if (_awaitingSnapshot &&
        widget.snapshotVersion != oldWidget.snapshotVersion) {
      _pendingStatus = null;
      _awaitingSnapshot = false;
    }
    if (!_needsOtp && _otp.text.isNotEmpty) _otp.clear();
    if ((!_canStart ||
            _checkingServer ||
            (_certificateNeedsTrust && !_canCorrectTlsName)) &&
        _showCredentials) {
      _secret.clear();
      _showCredentials = false;
    }
  }

  @override
  void dispose() {
    _secret.clear();
    _otp.clear();
    _secret.dispose();
    _otp.dispose();
    _domain.dispose();
    _tlsName.dispose();
    super.dispose();
  }

  void _openCredentials() {
    final host = widget.gateway['host'] as String;
    _domain.text = host;
    _tlsName.text = host;
    if (_savedPasswords.length == 1 && !_scopeHasPassword) {
      final scope = _savedPasswords.single;
      _domain.text = scope['domain'] as String;
      _tlsName.text = scope['tlsName'] as String;
    }
    setState(() {
      _showCredentials = true;
      _onDemand = false;
      _rememberPassword = true;
      _replacePassword = false;
      _error = null;
    });
  }

  void _cancelCredentials() {
    _secret.clear();
    setState(() {
      _showCredentials = false;
      _error = null;
    });
  }

  void _connect() {
    if (_pendingStatus != null ||
        !_canStart ||
        !_showCredentials ||
        _checkingServer ||
        (_certificateNeedsTrust && !_canCorrectTlsName)) {
      return;
    }
    final domain = _domain.text.trim();
    final tlsName = _tlsName.text.trim();
    final useSaved = _useSavedPassword;
    if (domain.isEmpty ||
        tlsName.isEmpty ||
        (!useSaved && _secret.text.isEmpty)) {
      setState(
        () => _error = domain.isEmpty || tlsName.isEmpty
            ? '请填写 UniVPN 认证域和 TLS 服务名。'
            : '请输入网关登录密码。',
      );
      return;
    }
    final secret = _secret.text;
    final onDemand = _onDemand;
    _secret.clear();
    _showCredentials = false;
    final gatewayId = _gatewayId;
    _run(
      onDemand ? 'arming' : 'connecting',
      () => gatewayId != null
          ? widget.credentialCommand!('connectUniVpn', {
              'expectedGateway': gatewayId,
              'domain': domain,
              'tlsName': tlsName,
              'onDemand': onDemand,
              'remember': !useSaved && _rememberPassword,
              'useSaved': useSaved,
              if (!useSaved) 'secret': secret,
            })
          : widget.connect!(widget.index, secret, domain, tlsName, onDemand),
    );
  }

  String _passwordScopeLabel(Json scope) =>
      '${scope['domain']} · ${scope['tlsName']}';

  void _selectPasswordScope(Json scope) {
    _secret.clear();
    setState(() {
      _domain.text = scope['domain'] as String;
      _tlsName.text = scope['tlsName'] as String;
      _replacePassword = false;
      _error = null;
    });
  }

  Future<void> _setAutoConnect(Json scope, bool enabled) async {
    final gatewayId = _gatewayId;
    if (gatewayId == null || _pendingStatus != null) return;
    await _run(
      'settingAutoConnect',
      () => widget.credentialCommand!('setUniVpnAutoConnect', {
        'expectedGateway': gatewayId,
        'domain': scope['domain'],
        'tlsName': scope['tlsName'],
        'enabled': enabled,
      }),
    );
  }

  void _forgetPassword(Json scope) {
    final gatewayId = _gatewayId;
    if (gatewayId == null || _pendingStatus != null) return;
    _run(
      'forgettingPassword',
      () => widget.credentialCommand!('forgetUniVpnPassword', {
        'expectedGateway': gatewayId,
        'domain': scope['domain'],
        'tlsName': scope['tlsName'],
      }),
    );
  }

  void _inspectCertificate() {
    if (_pendingStatus != null || _checkingServer || !_canStart) return;
    _showIdentity = true;
    _run('inspectingCertificate', () => widget.inspect!(widget.index));
  }

  Future<void> _confirmTrust(String fingerprint) async {
    if (_confirmingTrust ||
        _pendingStatus != null ||
        _checkingServer ||
        !_canStart) {
      return;
    }
    _confirmingTrust = true;
    try {
      final host = widget.gateway['host'] as String;
      final port = widget.gateway['port'] as int;
      final confirmed = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          scrollable: true,
          title: const Text('确认信任此证书？'),
          content: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text('仅为 $host:$port 固定此证书。请先通过可信渠道核对 SHA-256 指纹。'),
              const SizedBox(height: 8),
              SelectableText(fingerprint),
            ],
          ),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(context),
              child: const Text('取消'),
            ),
            FilledButton(
              onPressed: () => Navigator.pop(context, true),
              child: const Text('确认信任'),
            ),
          ],
        ),
      );
      if (!mounted || confirmed != true) return;
      if (_fingerprint != fingerprint ||
          !_canTrustCertificate ||
          _checkingServer ||
          !_canStart) {
        setState(() => _error = '证书或连接状态已变化，请重新检查。');
        return;
      }
      await _run(
        'trustingCertificate',
        () => widget.trust!(widget.index, fingerprint),
      );
    } finally {
      _confirmingTrust = false;
    }
  }

  void _submitOtp() {
    if (_pendingStatus != null || !_needsOtp) return;
    final code = _otp.text.trim();
    if (code.isEmpty) {
      setState(() => _error = '请输入 UniVPN 验证码。');
      return;
    }
    _otp.clear();
    _run('connecting', () => widget.submitOtp!(widget.index, code));
  }

  Future<void> _run(
    String pendingStatus,
    Future<String?> Function() submit,
  ) async {
    setState(() {
      _pendingStatus = pendingStatus;
      _error = null;
    });
    final error = await submit();
    if (!mounted) return;
    setState(() {
      _error = error;
      // 命令已受理时，等下一次快照再恢复操作，避免旧状态重复提交。
      _awaitingSnapshot = error == null;
      if (error != null) {
        if (pendingStatus == 'inspectingCertificate') _showIdentity = false;
        _pendingStatus = null;
      }
    });
  }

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

  Widget _certificateDetails(Json identity) {
    final fingerprint = _fingerprint;
    final protocol = switch (identity['protocol']) {
      'legacy' => '旧版',
      'v1' => 'v1',
      _ => null,
    };
    return _Panel(
      padding: const EdgeInsets.all(10),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          if (fingerprint != null) ...[
            if (identity['subject'] case final String subject)
              SelectableText('证书主体：$subject'),
            if (identity['issuer'] case final String issuer)
              SelectableText('签发者：$issuer'),
            if (identity['validFrom'] case final String validFrom)
              SelectableText('生效时间：$validFrom'),
            if (identity['validTo'] case final String validTo)
              SelectableText('到期时间：$validTo'),
            if (identity['tlsServerName'] case final String tlsName)
              SelectableText('TLS 服务名：$tlsName'),
            if (protocol != null) Text('UniVPN 协议：$protocol'),
            _field('SHA-256 指纹', fingerprint),
            if (_pin case final String pin when _certificateNeedsTrust)
              _field('原固定指纹', pin),
          ],
          if (identity['error'] case final String error)
            _Notice(error, warning: true),
          if (fingerprint != null &&
              _canTrustCertificate &&
              _canStart &&
              widget.trust != null)
            Align(
              alignment: Alignment.centerLeft,
              child: OutlinedButton(
                onPressed: () => _confirmTrust(fingerprint),
                child: const Text('信任此证书…'),
              ),
            ),
        ],
      ),
    );
  }

  Widget _privateField({
    required Key key,
    required String label,
    required TextEditingController controller,
    required VoidCallback submit,
    bool autofocus = false,
  }) => TextField(
    key: key,
    controller: controller,
    autofocus: autofocus,
    obscureText: true,
    autocorrect: false,
    enableSuggestions: false,
    enableIMEPersonalizedLearning: false,
    autofillHints: null,
    keyboardType: TextInputType.visiblePassword,
    textInputAction: TextInputAction.done,
    onSubmitted: (_) => submit(),
    decoration: InputDecoration(labelText: label),
  );

  @override
  Widget build(BuildContext context) {
    final host = widget.gateway['host'] as String;
    final username = widget.gateway['username'] as String?;
    final hasUsername = username?.trim().isNotEmpty ?? false;
    final pending = _pendingStatus != null || _checkingServer;
    final supportsAuto =
        hasUsername && _credential?['autoConnectSupported'] == true;
    final autoScope = supportsAuto
        ? (_credential?['autoScope'] as Json?)
        : null;
    // 关闭时只撤销宿主确认的授权，不随正在编辑的认证配置改变。
    final scope =
        autoScope ??
        (!_showCredentials && _savedPasswords.length == 1
            ? _savedPasswords.single
            : _savedScope);
    final address = _connection?['virtualAddress'] as String?;
    final status = switch (_pendingStatus ??
        (_checkingServer ? 'inspectingCertificate' : _status)) {
      null || 'disconnected' => _uniVpnSavedStatus,
      'arming' => '正在启用按需连接…',
      'armed' => '按需待命 · 命中流量后连接',
      'connecting' => '正在认证网关…',
      'waitingOtp' => '网关需要验证码',
      'disconnecting' => '正在断开网关…',
      'authenticated' when _authenticated => '已认证 · 网关隧道已建立',
      'failed' when _onDemandActive => '按需连接已暂停',
      'failed' => '网关连接失败',
      'inspectingCertificate' => '正在检查服务器证书…',
      'trustingCertificate' => '正在保存证书指纹…',
      'forgettingPassword' => '正在清除已保存密码…',
      'settingAutoConnect' => '正在更新自动认证授权…',
      _ => '正在等待网关状态…',
    };
    final error =
        _error ??
        (!pending && !_showCredentials
            ? (_connection?['error'] as String?)
            : null);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        _field('网关', host),
        _field('端口', '${widget.gateway['port']}'),
        _field('用户名', hasUsername ? username : null),
        if (widget.gateway['policy'] case final String policy)
          _field('规则出口', policy),
        if (hasUsername && _credential != null)
          Text(switch (_credential?['error']) {
            final String error => error,
            _ when _savedPasswords.isNotEmpty => '网关密码已保存',
            _ => '网关密码未保存',
          }),
        Semantics(liveRegion: true, child: Text(status)),
        if (_authenticated && !pending && address != null)
          Text('隧道虚拟地址：$address'),
        if (_status == 'failed' && !pending && !_showCredentials)
          Text(
            _certificateFailure
                ? '请先检查并核对网关证书，确认身份后再重新连接。'
                : '失败后不会自动重试，可手动重新连接或启用按需。',
          ),
        if (!_showCredentials && !pending) ...[
          if (_certificateNeedsTrust)
            Text(
              _pin == null ? '服务器证书未受信，请核对指纹。' : '服务器证书与已固定的指纹不同。',
              style: const TextStyle(color: caution),
            )
          else if (_pin != null)
            const Text('已固定此站点的证书指纹。')
          else if (_identity?['certificateTrusted'] == true)
            const Text('服务器证书受系统信任。'),
          if (_identity case final Json identity
              when _showIdentity || _certificateFailure) ...[
            const SizedBox(height: 8),
            _certificateDetails(identity),
          ],
        ],
        if (_showCredentials) ...[
          const SizedBox(height: 8),
          Wrap(
            spacing: 8,
            children: [
              ChoiceChip(
                label: const Text('手动连接'),
                selected: !_onDemand,
                onSelected: (_) => setState(() => _onDemand = false),
              ),
              ChoiceChip(
                label: const Text('按需连接'),
                selected: _onDemand,
                onSelected: (_) => setState(() => _onDemand = true),
              ),
            ],
          ),
          if (_onDemand)
            const Text(
              '命中此出口时才连接。5 分钟无实际流量会断开并继续待命。'
              '关闭按需、停止代理或退出程序会结束本次待命。',
              style: TextStyle(color: gray),
            ),
          const SizedBox(height: 8),
          if (_useSavedPassword) ...[
            const Text('将使用已保存的网关密码。'),
            if (_domain.text != host || _tlsName.text != host.toLowerCase())
              Text('认证域 ${_domain.text} · TLS ${_tlsName.text}'),
          ] else ...[
            _privateField(
              key: ValueKey('univpn-secret-${widget.index}'),
              label: '网关登录密码',
              controller: _secret,
              submit: _connect,
              autofocus: true,
            ),
            if (_gatewayId != null)
              CheckboxListTile(
                key: const ValueKey('remember-univpn-password'),
                contentPadding: EdgeInsets.zero,
                controlAffinity: ListTileControlAffinity.leading,
                title: const Text('记住密码'),
                subtitle: const Text('确认操作时保存到 Windows 凭据管理器'),
                value: _rememberPassword,
                onChanged: (value) =>
                    setState(() => _rememberPassword = value!),
              ),
          ],
          if (_gatewayId != null && _scopeHasPassword)
            Align(
              alignment: Alignment.centerLeft,
              child: TextButton(
                onPressed: () {
                  final replace = _useSavedPassword;
                  _secret.clear();
                  setState(() {
                    _replacePassword = replace;
                    _rememberPassword = true;
                    _error = null;
                  });
                },
                child: Text(_useSavedPassword ? '更新密码' : '使用已保存密码'),
              ),
            ),
        ],
        if (_gatewayId != null &&
            (_showCredentials || (supportsAuto && autoScope == null)) &&
            (_savedPasswords.length > 1 ||
                (_showCredentials &&
                    _savedPasswords.isNotEmpty &&
                    !_scopeHasPassword)))
          Align(
            alignment: Alignment.centerLeft,
            child: PopupMenuButton<Json>(
              enabled: !pending,
              onSelected: _selectPasswordScope,
              itemBuilder: (_) => [
                for (final scope in _savedPasswords)
                  PopupMenuItem(
                    value: scope,
                    child: Text(_passwordScopeLabel(scope)),
                  ),
              ],
              child: const Padding(
                padding: EdgeInsets.symmetric(vertical: 8),
                child: Text('选择已保存的认证配置'),
              ),
            ),
          ),
        if (_showCredentials)
          ExpansionTile(
            tilePadding: EdgeInsets.zero,
            initiallyExpanded: _canCorrectTlsName,
            expandedCrossAxisAlignment: CrossAxisAlignment.stretch,
            title: const Text('高级设置'),
            children: [
              const Text('默认使用网关地址。TLS 服务名须与网关证书匹配。'),
              const SizedBox(height: 8),
              TextField(
                controller: _domain,
                onChanged: (_) => setState(() {}),
                decoration: const InputDecoration(labelText: '认证域'),
              ),
              const SizedBox(height: 8),
              TextField(
                controller: _tlsName,
                onChanged: (_) => setState(() {}),
                decoration: const InputDecoration(labelText: 'TLS 服务名'),
              ),
            ],
          ),
        if (supportsAuto)
          RoutingSwitchTile(
            key: ValueKey('univpn-auto-connect-${widget.index}'),
            title: const Text('代理启动后按需自动认证'),
            subtitle: Text(switch (scope) {
              null when _savedPasswords.isEmpty => '请先在「连接网关」中记住密码。',
              null => '请选择已保存的认证配置。',
              _ =>
                '${_passwordScopeLabel(scope)}\n系统分流命中此出口时才使用已保存密码。验证码和证书确认仍需手动完成。',
            }),
            value: autoScope != null,
            onChanged:
                _gatewayId == null ||
                    pending ||
                    scope == null ||
                    (autoScope == null &&
                        (_status == 'disconnecting' ||
                            _certificateFailure ||
                            _certificateNeedsTrust ||
                            (_showCredentials && !_useSavedPassword)))
                ? null
                : (enabled) => _setAutoConnect(scope, enabled),
          ),
        if (_needsOtp && !pending && widget.submitOtp != null) ...[
          const SizedBox(height: 8),
          _privateField(
            key: ValueKey('univpn-otp-${widget.index}'),
            label: '验证码',
            controller: _otp,
            submit: _submitOtp,
          ),
        ],
        if (error != null) ...[
          const SizedBox(height: 8),
          _Notice(error, warning: true),
        ],
        const SizedBox(height: 4),
        Wrap(
          spacing: 6,
          runSpacing: 4,
          children: [
            if (_showCredentials) ...[
              TextButton(
                onPressed: _cancelCredentials,
                child: const Text('取消'),
              ),
              FilledButton(
                onPressed: pending ? null : _connect,
                child: Text(_onDemand ? '启用按需' : '开始认证'),
              ),
            ] else ...[
              TextButton(
                key: ValueKey('edit-univpn-${widget.index}'),
                onPressed: _canStart && !pending ? widget.edit : null,
                child: Text(hasUsername ? '编辑用户名' : '补充用户名'),
              ),
              if (_canStart &&
                  !pending &&
                  (_gatewayId != null || widget.connect != null))
                FilledButton(
                  onPressed: _certificateFailure
                      ? widget.inspect == null
                            ? null
                            : _inspectCertificate
                      : hasUsername && !_certificateNeedsTrust
                      ? _openCredentials
                      : null,
                  child: Text(_certificateFailure ? '检查并核对证书' : '连接网关'),
                ),
              if (_canStart &&
                  !pending &&
                  _canCorrectTlsName &&
                  (_gatewayId != null || widget.connect != null))
                OutlinedButton(
                  onPressed: hasUsername ? _openCredentials : null,
                  child: const Text('修改 TLS 服务名'),
                ),
              if (_gatewayId != null && _savedPasswords.length == 1)
                TextButton(
                  onPressed: pending
                      ? null
                      : () => _forgetPassword(_savedPasswords.single),
                  child: const Text('忘记密码'),
                ),
              if (_gatewayId != null && _savedPasswords.length > 1)
                PopupMenuButton<Json>(
                  enabled: !pending,
                  onSelected: _forgetPassword,
                  itemBuilder: (_) => [
                    for (final scope in _savedPasswords)
                      PopupMenuItem(
                        value: scope,
                        child: Text(_passwordScopeLabel(scope)),
                      ),
                  ],
                  child: const Padding(
                    padding: EdgeInsets.symmetric(horizontal: 12, vertical: 12),
                    child: Text('忘记密码'),
                  ),
                ),
              if (_canStart && widget.inspect != null && !_certificateFailure)
                OutlinedButton.icon(
                  onPressed: pending ? null : _inspectCertificate,
                  icon: const Icon(Icons.verified_user_outlined, size: 17),
                  label: const Text('检查服务器证书'),
                ),
              if (_needsOtp && !pending && widget.submitOtp != null)
                FilledButton(onPressed: _submitOtp, child: const Text('提交验证码')),
              if ((!_canStart || _onDemandActive) && widget.disconnect != null)
                OutlinedButton(
                  onPressed: pending || _status == 'disconnecting'
                      ? null
                      : () {
                          _secret.clear();
                          _otp.clear();
                          _run(
                            'disconnecting',
                            () => widget.disconnect!(widget.index),
                          );
                        },
                  child: Text(
                    autoScope != null
                        ? '断开并撤销自动认证'
                        : _onDemandActive
                        ? '关闭按需'
                        : '断开网关',
                  ),
                ),
            ],
          ],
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
    final value = username.text.trim();
    setState(() => saving = true);
    final failure = await widget.submit(value);
    if (!mounted) return;
    if (failure == null) {
      Navigator.pop(context, value);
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
