import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:routing_studio/bridge.dart';

Future<void> main(List<String> args) async {
  require(
    args.length == 2 || (args.length == 3 && args[2] == '--imports-only'),
    'Usage: dart tool/bridge_smoke.dart <bridge executable> <empty stage> [--imports-only]',
  );
  final executable = File(args[0]).absolute.path;
  final directory = Directory(args[1]).absolute;
  require(
    !await directory.exists() || await directory.list().isEmpty,
    'Bridge smoke requires an empty stage directory',
  );
  await directory.create(recursive: true);
  final outlet = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
  final alternate = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
  final provider = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
  var providerRequests = 0;
  var alternateProviderRequests = 0;
  provider.listen((request) async {
    providerRequests++;
    final alternateAccount =
        request.headers.value('X-RoutingStudio-Fixture') == 'fixture-account-b';
    if (alternateAccount) alternateProviderRequests++;
    final outletPort = alternateAccount ? alternate.port : outlet.port;
    request.response.write(
      'proxies:\n'
      '- {name: fixture-node, type: http, server: 127.0.0.1, port: $outletPort}\n',
    );
    await request.response.close();
  });
  final observedDestinations = <String>[];
  final accepted = <Socket>{};
  StreamSubscription<Socket> serve(
    ServerSocket server, {
    required bool deny,
  }) => server.listen((incoming) {
    accepted.add(incoming);
    final buffer = StringBuffer();
    var connected = false;
    incoming.listen(
      (bytes) {
        final text = ascii.decode(bytes);
        if (connected) {
          incoming.write(text);
          return;
        }
        buffer.write(text);
        if (!buffer.toString().contains('\r\n\r\n')) return;
        observedDestinations.add(buffer.toString().split(' ')[1]);
        final denied =
            deny || buffer.toString().contains('private.example:443');
        incoming.write(
          denied
              ? 'HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\n\r\n'
              : 'HTTP/1.1 200 Connection Established\r\n\r\n',
        );
        connected = !denied;
        if (denied) unawaited(incoming.close());
      },
      onDone: () {
        accepted.remove(incoming);
        incoming.destroy();
      },
    );
  });
  final subscriptions = [
    serve(outlet, deny: false),
    serve(alternate, deny: true),
  ];
  final configuration = File('${directory.path}/visual-profile.yaml');
  await configuration.writeAsString(
    'proxies:\n'
    '- {name: 办公出口, type: http, server: 127.0.0.1, port: ${outlet.port}}\n'
    '- {name: 备用出口, type: http, server: 127.0.0.1, port: ${alternate.port}}\n'
    'rules:\n- MATCH,办公出口\n',
  );
  final statePath = '${directory.path}/workspace.json';
  final roaming = '${directory.path}/roaming';
  final clashHome = '$roaming/io.github.clash-verge-rev.clash-verge-rev';
  await Directory('$clashHome/profiles').create(recursive: true);
  final index = File('$clashHome/profiles.yaml');
  final merged = File('$clashHome/clash-verge.yaml');
  final original = File('$clashHome/profiles/current.yaml');
  const currentProfile = '''
items:
- uid: current
  type: remote
  name: RoutingStudio Fixture
  url: https://sub.example.com/fixture-private-link
  file: current.yaml
  selected:
  - name: 自动导入出口
    now: fixture-node
- uid: other
  type: remote
  file: other.yaml
''';
  final mergedConfig =
      'proxy-providers:\n'
      '  FixtureProvider:\n'
      '    type: http\n'
      '    url: http://127.0.0.1:${provider.port}/fixture-private-provider\n'
      '    interval: 86400\n'
      '    header: {X-RoutingStudio-Fixture: [fixture-account-a]}\n'
      '    path: ./must-not-write-to-clash.yaml\n'
      'proxy-groups:\n'
      '- {name: 自动导入出口, type: select, proxies: [DIRECT], use: [FixtureProvider]}\n'
      'rules:\n- DOMAIN-SUFFIX,example.com,REJECT\n'
      '${List.generate(49, (index) => '- DOMAIN,fixture-$index.example,DIRECT\n').join()}'
      '- MATCH,自动导入出口\n';
  const originalConfig = 'rules:\n- MATCH,REJECT\n';
  await index.writeAsString('current: current\n$currentProfile');
  await merged.writeAsString(mergedConfig);
  await original.writeAsString(originalConfig);
  final vpnDirectory = await Directory(
    '$roaming/UniVPN/config',
  ).create(recursive: true);
  final vpnProfile = File('${vpnDirectory.path}/example.ini');
  const vpnText =
      '[GLOBAL]\nGatewayAddress=vpn.example.com\nGatewayPort=443\n'
      'UserName=\nProfileUser=fixture-user\nProfileInfo=fixture-private-value\n';
  await vpnProfile.writeAsString(vpnText);
  Process? process;
  StreamIterator<String>? replies;
  Json? lastState;

  Future<void> startBridge() async {
    final child = await Process.start(
      executable,
      [statePath],
      environment: {'APPDATA': roaming},
    );
    process = child;
    replies = StreamIterator(
      child.stdout.transform(utf8.decoder).transform(const LineSplitter()),
    );
    unawaited(child.stderr.drain<void>());
    const recoveryTimeout = Duration(seconds: 8);
    final elapsed = Stopwatch()..start();
    var maintenanceAcknowledged = false;
    while (elapsed.elapsed < recoveryTimeout) {
      child.stdin.writeln(jsonEncode({'id': 0, 'command': 'state'}));
      require(
        await replies!.moveNext().timeout(recoveryTimeout - elapsed.elapsed),
        'Bridge exited before startup recovery finished',
      );
      final reply = jsonDecode(replies!.current) as Json;
      require(
        reply['id'] == 0 && reply['error'] == null,
        'Bridge startup recovery state request failed',
      );
      final state = reply['state'] as Json;
      checkedStateLogs(state);
      if (!maintenanceAcknowledged && state['update'] is Json) {
        maintenanceAcknowledged = true;
        child.stdin.writeln(
          jsonEncode({'id': 0, 'command': 'completeUpdateStartup'}),
        );
        require(
          await replies!.moveNext().timeout(recoveryTimeout - elapsed.elapsed),
          'Bridge exited before maintenance startup acknowledgment',
        );
        final acknowledgment = jsonDecode(replies!.current) as Json;
        require(
          acknowledgment['id'] == 0 && acknowledgment['error'] == null,
          'Bridge maintenance startup acknowledgment failed',
        );
      }
      if (state['busy'] == false) return;
      await Future<void>.delayed(const Duration(milliseconds: 30));
    }
    throw StateError('Bridge startup recovery did not finish');
  }

  Future<void> closeBridge() async {
    final child = process!;
    await child.stdin.close();
    require(
      await child.exitCode.timeout(const Duration(seconds: 8)) == 0,
      'Bridge did not exit on EOF',
    );
    process = null;
    await replies!.cancel();
    replies = null;
  }

  try {
    await startBridge();
    var id = 0;
    Future<Json> request(
      String command, [
      Json params = const {},
      String? expectedError,
    ]) async {
      if (command == 'start') {
        final capture = lastState?['capture'];
        require(
          capture?['mode'] == 'manual' && capture?['active'] == false,
          'Smoke must never start outside manual mode',
        );
      }
      process!.stdin.writeln(
        jsonEncode({'id': ++id, 'command': command, ...params}),
      );
      final reader = replies!;
      require(
        await reader.moveNext().timeout(const Duration(seconds: 8)),
        'Missing bridge reply',
      );
      final response = jsonDecode(reader.current) as Json;
      require(response['id'] == id, 'Reply ID mismatch');
      final error = response['error'] as String?;
      require(
        expectedError == null
            ? error == null
            : error?.contains(expectedError) == true,
        '$command: $error',
      );
      require(
        !reader.current.contains('fixture-private-link') &&
            !reader.current.contains('fixture-private-provider'),
        'Bridge exposed a subscription or provider URL',
      );
      checkedStateLogs(response['state'] as Json);
      lastState = response['state'] as Json;
      return response;
    }

    Future<Json> send(
      String command, [
      Json parameters = const {},
      String? expectedError,
    ]) async =>
        (await request(command, parameters, expectedError))['state'] as Json;

    Future<Json> waitFor(bool Function(Json) ready) async {
      Json? last;
      for (var attempt = 0; attempt < 85; attempt++) {
        final state = await send('state');
        last = state;
        if (ready(state)) return state;
        await Future<void>.delayed(const Duration(milliseconds: 90));
      }
      throw StateError(
        'Bridge did not reach expected state: ${jsonEncode(last?['records'])}',
      );
    }

    Json vpn(Json state) => state['uniVpn'] as Json;
    List<Json> gateways(Json accounts) =>
        (accounts['gateways'] as List).cast<Json>();
    bool hasGateway(Json accounts, String host, int port, String? username) =>
        gateways(accounts).any(
          (row) =>
              row['host'] == host &&
              row['port'] == port &&
              row['username'] == username,
        );

    final manualCapture = await send('setCaptureMode', {'value': 'manual'});
    require(
      manualCapture['capture']?['mode'] == 'manual' &&
          manualCapture['capture']?['active'] == false,
      'Smoke must never apply system capture',
    );
    final initially = vpn(await send('state'));
    require(
      initially['found'] == true && initially['available'] == 1,
      'UniVPN was not found',
    );
    require(
      initially['autoImport'] == false &&
          (initially['gateways'] as List).isEmpty,
      'UniVPN discovery imported without consent',
    );
    await requireIniUnchanged(vpnProfile, vpnText);
    await vpnProfile.writeAsString(vpnText.replaceFirst('443', '8443'));
    await send('importUniVpn', const {}, '已变化');
    final importedState = await send('importUniVpn');
    final importedGateway =
        ((vpn(importedState)['gateways'] as List).single as Json);
    final credential = importedGateway['credential'] as Json;
    require(
      credential.length == 5 &&
          RegExp(
            r'^[0-9A-F]{64}$',
          ).hasMatch(credential['gatewayId'] as String) &&
          (credential['saved'] as List).isEmpty &&
          credential.containsKey('error') &&
          credential['error'] == null &&
          credential.containsKey('autoScope') &&
          credential['autoScope'] == null &&
          credential['autoConnectSupported'] == true,
      'A newly imported gateway must not have saved or authorized credentials',
    );
    require(
      importedGateway.length == 9 &&
          importedGateway['host'] == 'vpn.example.com' &&
          importedGateway['port'] == 8443 &&
          importedGateway['username'] == 'fixture-user' &&
          importedGateway['certificateSha256'] == null &&
          importedGateway['serverIdentity'] == null &&
          importedGateway['checkingServer'] == false &&
          importedGateway['connection']?['status'] == 'disconnected' &&
          (importedGateway['policy'] as String).startsWith(
            'UniVPN · vpn.example.com:8443 · ',
          ) &&
          importedGateway.keys.toSet().difference({
            'host',
            'port',
            'username',
            'certificateSha256',
            'serverIdentity',
            'checkingServer',
            'credential',
            'connection',
            'policy',
          }).isEmpty,
      'UniVPN did not fall back to ProfileUser for an empty UserName',
    );
    await requireIniUnchanged(vpnProfile, vpnText.replaceFirst('443', '8443'));
    require(
      importedState['profile'] == 'UniVPN 分流' &&
          (importedState['policies'] as List).contains(
            importedGateway['policy'],
          ) &&
          importedState['running'] == false,
      'UniVPN did not create its inactive native profile',
    );
    require(
      !(await File(statePath).readAsString()).contains('fixture-private-value'),
      'UniVPN persisted private content',
    );
    await send('setUniVpnAutoImport', {'enabled': true});
    await vpnProfile.writeAsString(vpnText);
    final updated = vpn(await send('detectUniVpn'));
    require(
      ((updated['gateways'] as List).single as Json)['port'] == 443,
      'Opted-in UniVPN auto import did not refresh the endpoint',
    );
    final unsupported = File('${vpnDirectory.path}/unsupported.ini');
    const unsupportedIni =
        '[GLOBAL]\nGatewayAddress=user:secret@example.com\nGatewayPort=443\n';
    await unsupported.writeAsString(unsupportedIni);
    await vpnProfile.writeAsString(vpnText.replaceFirst('443', '9443'));
    final incomplete = vpn(await send('detectUniVpn'));
    require(
      incomplete['incomplete'] == true &&
          incomplete['available'] == 1 &&
          ((incomplete['gateways'] as List).single as Json)['port'] == 443,
      'Incomplete UniVPN scan overwrote previous results',
    );
    await requireIniUnchanged(vpnProfile, vpnText.replaceFirst('443', '9443'));
    await requireIniUnchanged(unsupported, unsupportedIni);

    await send('setUniVpnAutoImport', {'enabled': false});
    const missingUsernameIni =
        '[GLOBAL]\r\nGatewayAddress=vpn.example.com\r\nGatewayPort=9443\r\n'
        'ProfileInfo=fixture-private-value\r\n';
    await vpnProfile.writeAsString(missingUsernameIni);
    await unsupported.writeAsString(missingUsernameIni);
    final missingScan = vpn(await send('detectUniVpn'));
    require(
      missingScan['available'] == 1 && missingScan['incomplete'] == false,
      'The fixture gateway without a username was not discovered',
    );
    final missing = vpn(await send('importUniVpn'));
    require(
      gateways(missing).length == 1 &&
          hasGateway(missing, 'vpn.example.com', 9443, null),
      'Import did not retain the gateway with a missing username',
    );
    await requireIniUnchanged(vpnProfile, missingUsernameIni);

    const manualUsername = 'fixture-manual-user';
    final edited = vpn(
      await send('setUniVpnUsername', {'index': 0, 'username': manualUsername}),
    );
    require(
      gateways(edited).length == 1 &&
          hasGateway(edited, 'vpn.example.com', 9443, manualUsername),
      'The IPC edit did not save the username for the original gateway',
    );
    final savedWorkspace = base64Encode(await File(statePath).readAsBytes());
    final rejected = vpn(
      await send('setUniVpnUsername', {
        'index': 0,
        'username': 'invalid\u0001username',
      }, '用户名须为'),
    );
    final afterRejection = vpn(await send('state'));
    require(
      jsonEncode(gateways(rejected)) == jsonEncode(gateways(edited)) &&
          jsonEncode(gateways(afterRejection)) ==
              jsonEncode(gateways(edited)) &&
          base64Encode(await File(statePath).readAsBytes()) == savedWorkspace,
      'The rejected control character edit changed the saved gateway',
    );
    await requireIniUnchanged(vpnProfile, missingUsernameIni);
    await requireIniUnchanged(unsupported, missingUsernameIni);

    // 关闭自动导入时重启，单独验证工作区持久化。
    await closeBridge();
    await startBridge();
    final restored = vpn(await send('state'));
    require(
      restored['autoImport'] == false &&
          gateways(restored).length == 1 &&
          hasGateway(restored, 'vpn.example.com', 9443, manualUsername),
      'The saved username did not survive restarting the bridge',
    );
    final automatic = vpn(await send('setUniVpnAutoImport', {'enabled': true}));
    require(
      automatic['autoImport'] == true &&
          hasGateway(automatic, 'vpn.example.com', 9443, manualUsername),
      'Enabling automatic import overwrote the manual username',
    );
    // 新网关证明这次扫描实际导入了源文件，而不是返回旧状态。
    final refreshIni = vpnText.replaceFirst(
      'vpn.example.com',
      'refresh.example.com',
    );
    await unsupported.writeAsString(refreshIni);
    final refreshed = vpn(await send('detectUniVpn'));
    require(
      refreshed['autoImport'] == true &&
          refreshed['available'] == 2 &&
          refreshed['incomplete'] == false &&
          gateways(refreshed).length == 2 &&
          hasGateway(refreshed, 'refresh.example.com', 443, 'fixture-user') &&
          hasGateway(refreshed, 'vpn.example.com', 9443, manualUsername),
      'Automatic refresh did not import the new gateway or overwrote the manual username',
    );
    await requireIniUnchanged(vpnProfile, missingUsernameIni);
    await requireIniUnchanged(unsupported, refreshIni);

    await unsupported.writeAsString(unsupportedIni);
    await send('detectUniVpn');
    final rejectedPartialImport = vpn(
      await send('importUniVpn', const {}, '检测不完整'),
    );
    require(
      rejectedPartialImport['incomplete'] == true &&
          rejectedPartialImport['available'] == 1 &&
          jsonEncode(gateways(rejectedPartialImport)) ==
              jsonEncode(gateways(refreshed)),
      'Manual import from a partial scan replaced the saved sites',
    );
    await requireIniUnchanged(unsupported, unsupportedIni);
    await unsupported.writeAsString(refreshIni);
    await send('detectUniVpn');

    final first = await send('state');
    final applications =
        (await request('applications'))['applications'] as List;
    require(
      applications.cast<Json>().every(
        (application) =>
            (application['Process'] as String).endsWith('.exe') &&
            !application.values.any((value) => '$value'.contains('\\')),
      ),
      'Application discovery exposed paths instead of application names',
    );
    require(
      first['detectedClash']?['generated'] == true &&
          first['profile'] == 'UniVPN 分流' &&
          first['running'] == false,
      'Startup must detect without importing or starting',
    );
    await File(
      '${directory.path}/preview-empty.json',
    ).writeAsString(jsonEncode(first));
    final clashPreview = await send('importClash');
    require(
      clashPreview['profile'] == 'UniVPN 分流' &&
          clashPreview['running'] == false &&
          clashPreview['clashImportPreview']?['rules'] == 51 &&
          clashPreview['clashImportPreview']?['issue'] == null &&
          clashPreview['clashImportPreview']?['subscriptionName'] ==
              'RoutingStudio Fixture',
      'Preview must summarize without importing or starting',
    );
    await send('discardClashImport');
    await send('confirmClashImport', {}, '预览已失效');
    await send('importClash');
    await merged.writeAsString(originalConfig);
    final stale = await send('confirmClashImport', {}, '配置已变化');
    require(
      stale['profile'] == 'UniVPN 分流',
      'Stale preview changed the active profile',
    );
    await merged.writeAsString(mergedConfig);
    await send('importClash');
    final imported = await send('confirmClashImport');
    final selection = (imported['policyGroups'] as List).cast<Json>().single;
    require(
      selection['name'] == '自动导入出口' &&
          selection['selected'] == 'fixture-node' &&
          (selection['options'] as List).first == 'DIRECT',
      'Detected Clash selection was not retained ahead of the default DIRECT',
    );
    require(
      imported['profile'] == 'clash-verge.yaml' &&
          imported['clash']?['subscriptionName'] == 'RoutingStudio Fixture' &&
          imported['clash']?['ruleCount'] == 51 &&
          (imported['clash']?['rulePreview'] as List).first ==
              'DOMAIN-SUFFIX,example.com,REJECT' &&
          (imported['clash']?['proxyProviderNames'] as List).single ==
              'FixtureProvider' &&
          (imported['rules'] as List).isEmpty &&
          imported['running'] == false &&
          providerRequests == 0 &&
          await merged.readAsString() == mergedConfig &&
          await original.readAsString() == originalConfig &&
          await index.readAsString() == 'current: current\n$currentProfile',
      'Confirmed import must leave Clash files and proxy unchanged',
    );
    require(
      checkedStateLogs(imported).any(
        (entry) =>
            entry['source'] == '工作区' &&
            (entry['message'] as String).contains('已导入配置'),
      ),
      'The confirmed import was missing its workspace log',
    );
    final persisted = jsonDecode(await File(statePath).readAsString()) as Json;
    require(
      persisted['ClashSubscriptionName'] == 'RoutingStudio Fixture' &&
          !jsonEncode(persisted).contains('fixture-private-link'),
      'Subscription name did not persist or URL leaked to workspace storage',
    );
    final firstPage = await request('readClashRules', {'offset': 0});
    final lastPage = await request('readClashRules', {'offset': 50});
    require(
      (firstPage['importedRules'] as List).length == 50 &&
          firstPage['importedRules'][0] == 'DOMAIN-SUFFIX,example.com,REJECT' &&
          (lastPage['importedRules'] as List).single == 'MATCH,自动导入出口' &&
          (await request('state'))['importedRules'] == null,
      'Original rules did not keep their order or returned a full page during polling',
    );
    if (!args.contains('--imports-only')) {
      require(
        (await send('state'))['canStart'] == true,
        'Detected profile should start without validation',
      );
      await send('start');
      final autoRunning = await waitFor((state) => state['busy'] == false);
      require(
        autoRunning['running'] == true && providerRequests > 0,
        'The detected profile or its HTTP provider failed to start: ${autoRunning['message']}',
      );
      final port = autoRunning['addresses'][0]['port'] as int;
      await connect(
        port,
        'forwarded.example:443',
        expectSuccess: true,
        verifyPayload: true,
      );
      await connect(port, 'blocked.example.com:443', expectSuccess: false);
      require(
        observedDestinations.contains('forwarded.example:443') &&
            !observedDestinations.contains('blocked.example.com:443'),
        'Imported rules did not forward and reject through the expected outlet',
      );
      await waitFor(
        (state) => checkedStateLogs(state).any(
          (entry) =>
              entry['source'] == '自研路由核心' &&
              (entry['message'] as String).contains('forwarded.example:443'),
        ),
      );
      await send('stop');
      await waitFor(
        (state) => state['busy'] == false && state['running'] == false,
      );
      require(
        await merged.readAsString() == mergedConfig &&
            !await File('$clashHome/must-not-write-to-clash.yaml').exists(),
        'Running the provider modified the Clash source directory',
      );
      final cachedRequests = providerRequests;
      await send('validate');
      final cached = await waitFor((state) => state['busy'] == false);
      require(
        cached['validated'] == true && providerRequests == cachedRequests,
        'Validation re-downloaded an unchanged provider before expiration',
      );
      final alternateProfile = File(
        '${directory.path}/provider-account-b.yaml',
      );
      await alternateProfile.writeAsString(
        mergedConfig
            .replaceFirst('fixture-account-a', 'fixture-account-b')
            .replaceFirst('proxies: [DIRECT], use:', 'use:'),
      );
      await send('profile', {'value': alternateProfile.path});
      await send('confirmClashImport');
      await send('start');
      final alternateRunning = await waitFor((state) => state['busy'] == false);
      require(
        alternateRunning['running'] == true && alternateProviderRequests > 0,
        'The same provider URL with another account reused the first cache',
      );
      await connect(
        alternateRunning['addresses'][0]['activePort'] as int,
        'account-b.example:443',
        expectSuccess: false,
      );
      await waitFor(
        (state) => (state['records'] as List).cast<Json>().any(
          (record) =>
              record['target'] == 'account-b.example:443' &&
              (record['problem'] as String?)?.contains('认证失败') == true,
        ),
      );
      await send('stop');
      await waitFor(
        (state) => state['busy'] == false && state['running'] == false,
      );
      final inlineProfile = File('${directory.path}/provider-inline.yaml');
      await inlineProfile.writeAsString(
        'proxy-providers:\n'
        '  InlineFixture:\n'
        '    type: inline\n'
        '    payload:\n'
        '    - {name: inline-node, type: http, server: 127.0.0.1, port: ${outlet.port}}\n'
        'proxy-groups:\n'
        '- {name: InlineOutlet, type: select, use: [InlineFixture]}\n'
        'rules:\n- MATCH,InlineOutlet\n',
      );
      await send('profile', {'value': inlineProfile.path});
      await send('confirmClashImport');
      await send('start');
      final inlineRunning = await waitFor((state) => state['busy'] == false);
      require(
        inlineRunning['running'] == true &&
            inlineRunning['capture']?['active'] == false,
        'Inline provider did not start in manual mode: ${inlineRunning['message']}',
      );
      await connect(
        inlineRunning['addresses'][0]['activePort'] as int,
        'inline-provider.example:443',
        expectSuccess: true,
        verifyPayload: true,
      );
      require(
        observedDestinations.contains('inline-provider.example:443'),
        'Inline provider was not used',
      );
      await send('stop');
      await waitFor(
        (state) => state['busy'] == false && state['running'] == false,
      );
      await send('importClash');
      await send('confirmClashImport');
      const executableName = 'curl.exe';
      await send('setRule', {
        'index': -1,
        'rule': {
          'kind': 0,
          'target': executableName,
          'port': '',
          'policy': 'REJECT',
        },
      });
      await send('start');
      final applicationRunning = await waitFor(
        (state) => state['busy'] == false,
      );
      require(
        applicationRunning['dirty'] == false &&
            applicationRunning['hasRuleFile'] == true,
        'Starting did not save application rules in the workspace',
      );
      require(
        applicationRunning['running'] == true,
        'Application-rule startup failed: ${applicationRunning['message']}',
      );
      final processPort =
          applicationRunning['addresses'][0]['activePort'] as int;
      final blockedProcess = await Process.run(
        '${Platform.environment['WINDIR']}/System32/curl.exe',
        [
          '-q',
          '--silent',
          '--noproxy',
          '',
          '--proxy',
          'http://127.0.0.1:$processPort',
          '--proxytunnel',
          '--max-time',
          '4',
          '--write-out',
          '%{http_connect}',
          'http://process-rule.example:443/',
        ],
      );
      require(
        blockedProcess.exitCode != 0 &&
            (blockedProcess.stdout as String).trim() == '403',
        'The actual curl.exe process must be explicitly rejected: ${blockedProcess.stdout}',
      );
      final applicationEvidence = await waitFor(
        (state) => (state['records'] as List).cast<Json>().any(
          (record) =>
              record['target'] == 'process-rule.example:443' &&
              (record['matchedRule'] as String).contains(
                'PROCESS-NAME,$executableName',
              ) &&
              record['problem'] == '规则拒绝连接',
        ),
      );
      require(
        !observedDestinations.contains('process-rule.example:443'),
        'Process matching used the upstream despite the application rejection',
      );
      await File(
        '${directory.path}/preview-application-running.json',
      ).writeAsString(jsonEncode(applicationEvidence));
      await send('stop');
      await waitFor(
        (state) => state['busy'] == false && state['running'] == false,
      );
      await send('remove', {'index': 0});
      stdout.writeln(
        'PASS detected Clash profile: offline import, ordered rules, HTTP provider, '
        'real tunnel payload, rejected match and clean stop.',
      );
    }
    await merged.writeAsString(
      mergedConfig.replaceFirst('type: http', 'type: file'),
    );
    final unsupportedClash = await send('importClash');
    require(
      (unsupportedClash['clashImportPreview']['issue'] as String).contains(
        '外部本地文件',
      ),
      'A file provider should give an actionable preview warning',
    );
    final readOnlyClash = await send('confirmClashImport');
    require(
      readOnlyClash['canStart'] == false &&
          readOnlyClash['clash']['ruleCount'] == 51,
      'Unsupported providers must not start or hide imported rules',
    );
    await merged.writeAsString(mergedConfig);
    await index.writeAsString('current: other\n$currentProfile');
    final changed = await send('importClash', {}, '配置已变化');
    require(
      changed['profile'] == 'clash-verge.yaml',
      'Changed source imported',
    );
    await index.writeAsString('current: missing\n$currentProfile');
    final none = await send('detectClash');
    require(none['detectedClash'] == null, 'Stale merged file was detected');
    await index.writeAsString('current: current\n$currentProfile');
    await merged.writeAsString('mode: rule\n');
    final detectedOriginal = await send('detectClash');
    require(
      detectedOriginal['detectedClash']?['generated'] == false &&
          detectedOriginal['profile'] == 'clash-verge.yaml',
      'Fallback must detect without replacing the imported profile',
    );
    await send('importClash');
    final importedOriginal = await send('confirmClashImport');
    require(
      importedOriginal['profile'] == 'current.yaml',
      'Failed to import the selected original file',
    );
    final manual = await send('profile', {'value': configuration.path});
    require(
      manual['profile'] == 'current.yaml' &&
          manual['clashImportPreview']?['outlets'] == 2 &&
          gateways(vpn(manual)).length == 2,
      'Manual preview must count only Clash outlets and preserve UniVPN sites',
    );
    final manualContents = await configuration.readAsString();
    await configuration.writeAsString(
      manualContents.replaceFirst('MATCH,办公出口', 'MATCH,备用出口'),
    );
    await send('confirmClashImport', {}, '配置已变化');
    await configuration.writeAsString(manualContents);
    await send('profile', {'value': configuration.path});
    final manualImport = await send('confirmClashImport');
    require(
      manualImport['clash']?['subscriptionName'] == null,
      'Manual import should not inherit a previous subscription name',
    );
    await send('setRule', {'index': -1, 'rule': rule(1, 'example.com', '')});
    await send('setRule', {'index': -1, 'rule': rule(0, 'mstsc.exe', '')});
    await send('setRule', {'index': -1, 'rule': rule(2, '192.0.2.8', '8443')});
    final mismatch = await send('importClash', {}, '缺少现有规则');
    require(
      mismatch['profile'] == 'visual-profile.yaml' &&
          (mismatch['rules'] as List).length == 3,
      'Incompatible import changed an existing profile or its rules',
    );

    final workspaceFile = File(statePath);
    final rulesFile = File('${directory.path}/rules.json');
    await send('saveRules', {'value': rulesFile.path});
    final savedWorkspaceText = await workspaceFile.readAsString();
    final savedRulesText = await rulesFile.readAsString();
    final pathAlias = '${directory.path}/roaming/..';
    await send('saveRules', {'value': '$pathAlias/workspace.json'}, '独立');
    await send('exportRules', {
      'value': '$pathAlias/visual-profile.yaml',
    }, '独立');
    await send('exportRules', {'value': '$pathAlias/rules.json'}, '独立');
    await send('profile', {
      'value': '$pathAlias/workspace.json',
    }, '请选择原始 Clash');
    require(
      await workspaceFile.readAsString() == savedWorkspaceText &&
          await rulesFile.readAsString() == savedRulesText &&
          await configuration.readAsString() == manualContents,
      'An equivalent path bypassed the workspace, profile or rules guard',
    );

    final missingRules = File('${directory.path}/never-created-rules.json');
    final corruptRules = File('${directory.path}/corrupt-rules.json');
    await corruptRules.writeAsString('{');
    for (final unavailable in [missingRules, corruptRules]) {
      await closeBridge();
      final brokenWorkspace = jsonDecode(savedWorkspaceText) as Json;
      brokenWorkspace['RulesPath'] = unavailable.path;
      await workspaceFile.writeAsString(jsonEncode(brokenWorkspace));
      await startBridge();
      final blocked = await send('state');
      require(
        blocked['profile'] == 'visual-profile.yaml' &&
            blocked['rulesRestoreIssue'] is String &&
            blocked['canStart'] == false &&
            blocked['running'] == false &&
            blocked['coreProcessId'] == null,
        'A missing or corrupt saved rule file did not block startup',
      );
      await send('start', const {}, '未能恢复');
      await send('validate', const {}, '未能恢复');
      await send('saveRules', {'value': unavailable.path}, '未能恢复');
      require(
        !await missingRules.exists() &&
            await corruptRules.readAsString() == '{',
        'A blocked rule save changed the unavailable rule file',
      );
      final recovered = await send('loadRules', {'value': rulesFile.path});
      require(
        recovered['rulesRestoreIssue'] == null &&
            recovered['canStart'] == true &&
            jsonEncode(recovered['rules']) == jsonEncode(mismatch['rules']) &&
            await rulesFile.readAsString() == savedRulesText,
        'Reopening the saved rules did not restore startup',
      );
    }

    await closeBridge();
    final legacyWorkspace = jsonDecode(savedWorkspaceText) as Json;
    legacyWorkspace.remove('ProfileFingerprint');
    legacyWorkspace.remove('ProfileRoutingFingerprint');
    await workspaceFile.writeAsString(jsonEncode(legacyWorkspace));
    await startBridge();
    final legacy = await send('state');
    require(
      legacy['canStart'] == true &&
          legacy['issue'] == null &&
          (legacy['rules'] as List).length == 3,
      'A legacy workspace without a fingerprint did not restore',
    );
    await send('profile', {'value': configuration.path});
    await send('confirmClashImport');
    await closeBridge();
    await configuration.writeAsString(
      manualContents.replaceFirst(
        'rules:\n',
        'rules:\n- DOMAIN,reimport-only.example,REJECT\n',
      ),
    );
    await startBridge();
    final unconfirmed = await send('state');
    const pendingConfirmation = 'Clash 分流配置待确认';
    require(
      unconfirmed['canStart'] == false &&
          (unconfirmed['issue'] as String).contains(pendingConfirmation) &&
          unconfirmed['rulesRestoreIssue'] == null,
      'Restart accepted changed Clash contents without confirmation',
    );
    await send('start', const {}, pendingConfirmation);
    await send('profile', {'value': configuration.path});
    final reconfirmed = await send('confirmClashImport');
    require(
      reconfirmed['canStart'] == true &&
          reconfirmed['issue'] == null &&
          reconfirmed['clash']['ruleCount'] == 2 &&
          (reconfirmed['rules'] as List).length == 3,
      'Confirming changed contents lost the saved overlay rules or did not restore startup',
    );

    if (args.contains('--imports-only')) {
      await closeBridge();
      stdout.writeln(
        'PASS UniVPN username editing, restart and auto import; '
        'Clash import, restart confirmation, path protection and saved-rule recovery.',
      );
      return;
    }
    await send('setRule', {'index': -1, 'rule': rule(1, '', '')}, '域名');
    await send('setRule', {
      'index': -1,
      'rule': {...rule(1, 'example.com', ''), 'policy': '备用出口'},
    });
    await send('move', {'index': 2, 'destination': 1});
    await send('move', {'index': 1, 'destination': 2});
    final ready = await send('saveRules', {
      'value': '${directory.path}/rules.json',
    });
    require(
      ready['dirty'] == false && (ready['rules'] as List).length == 4,
      'Rules not saved',
    );
    await File(
      '${directory.path}/preview-ready.json',
    ).writeAsString(jsonEncode(ready));
    await send('exportRules', {'value': '${directory.path}/rules.js'});
    require(
      await File('${directory.path}/rules.js').exists(),
      'Export missing',
    );
    await send('validate');
    final checked = await waitFor((state) => state['busy'] == false);
    require(
      checked['validated'] == true,
      'Core validation failed: ${checked['message']}',
    );
    await send('start');
    final running = await waitFor((state) => state['busy'] == false);
    require(
      running['running'] == true,
      'Core startup failed: ${running['message']}',
    );
    final ports = (running['addresses'] as List)
        .cast<Json>()
        .map((row) => row['port'] as int)
        .toList();
    final monitor = await waitFor(
      (state) => state['monitoringConnections'] == true,
    );
    require(
      monitor['connectionsStale'] == false &&
          monitor['connectionsIssue'] == null,
      'A fresh controller response was not marked live',
    );
    final spare = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
    final stagedPort = spare.port;
    await spare.close();
    final staged = await send('setPort', {'value': null, 'port': stagedPort});
    require(
      staged['addresses'][0]['port'] == stagedPort &&
          staged['addresses'][0]['activePort'] == ports[0],
      'Editing the port changed the active listener before apply',
    );
    final reverted = await send('setPort', {'value': null, 'port': ports[0]});
    require(
      reverted['addresses'][0]['port'] == ports[0] &&
          reverted['addresses'][0]['activePort'] == ports[0] &&
          reverted['coreProcessId'] == running['coreProcessId'],
      'Restoring the active port changed or restarted its listener',
    );
    await connect(ports[0], 'example.com:443', expectSuccess: true);
    await connect(ports[1], 'private.example:443', expectSuccess: false);
    final records = await waitFor(
      (state) => (state['records'] as List).length >= 2,
    );
    require(
      (records['records'] as List).cast<Json>().any(
        (record) => (record['problem'] as String?)?.contains('认证失败') == true,
      ),
      'No upstream failure in records',
    );
    require(
      (records['records'] as List).cast<Json>().any(
        (record) =>
            record['target'] == 'example.com:443' &&
            record['matchedRule'] == 'DomainSuffix(example.com)' &&
            record['outlet'] == '办公出口' &&
            record['problem'] == null,
      ),
      'No successful record through the first overlapping rule',
    );
    await File(
      '${directory.path}/preview-running.json',
    ).writeAsString(jsonEncode(records));
    final burst = List.generate(150, (index) => 'queued-$index.example:443');
    for (var offset = 0; offset < burst.length; offset += 15) {
      await Future.wait(
        burst
            .skip(offset)
            .take(15)
            .map(
              (target) => connect(
                ports[0],
                target,
                expectSuccess: true,
                verifyPayload: true,
              ),
            ),
      );
    }
    await send('stop');
    final stopped = await waitFor(
      (state) => state['busy'] == false && state['running'] == false,
    );
    final stoppedTargets = (stopped['records'] as List)
        .cast<Json>()
        .map((record) => record['target'])
        .toSet();
    require(
      burst.every(stoppedTargets.contains),
      'Stopping discarded records queued since the last poll',
    );
    await send('setPort', {'value': 'mstsc.exe', 'port': ports[0]}, '其他入口');
    await send('move', {'index': 3, 'destination': 0});
    final reordered = await send('saveRules');
    require(
      reordered['dirty'] == false && reordered['rules'][0]['policy'] == '备用出口',
      'New first rule was not saved',
    );
    await send('start');
    final restarted = await waitFor((state) => state['busy'] == false);
    require(
      restarted['running'] && restarted['addresses'][1]['port'] == ports[1],
      'Immediate restart changed the port',
    );
    await connect(ports[0], 'example.com:443', expectSuccess: false);
    await waitFor(
      (state) => (state['records'] as List).cast<Json>().any(
        (record) =>
            record['target'] == 'example.com:443' &&
            record['outlet'] == '备用出口' &&
            (record['problem'] as String?)?.contains('认证失败') == true,
      ),
    );
    await closeBridge();
    final coreExited = await Process.run(
      '${Platform.environment['WINDIR']}/System32/WindowsPowerShell/v1.0/powershell.exe',
      [
        '-NoProfile',
        '-NonInteractive',
        '-Command',
        'if (Get-Process -Id ${restarted['coreProcessId']} -ErrorAction SilentlyContinue) { exit 1 }',
      ],
    );
    require(coreExited.exitCode == 0, 'The core still exists after bridge EOF');
    for (final port in ports) {
      final listener = await ServerSocket.bind(
        InternetAddress.loopbackIPv4,
        port,
        shared: true,
      );
      await listener.close();
    }
    final savedSettings =
        jsonDecode(await File(statePath).readAsString()) as Json;
    require(
      !savedSettings.keys.any((key) => key.toLowerCase() == 'logs') &&
          !jsonEncode(savedSettings).contains('forwarded.example:443'),
      'Connection logs were saved in the workspace',
    );
    final startupProfile = vpnText
        .replaceFirst('vpn.example.com', 'startup.example.com')
        .replaceFirst('443', '10443');
    await unsupported.writeAsString(startupProfile);
    await startBridge();
    final startupState = await send('state');
    final startupVpn = vpn(startupState);
    require(
      startupVpn['autoImport'] == true &&
          gateways(startupVpn).length == 2 &&
          hasGateway(
            startupVpn,
            'startup.example.com',
            10443,
            'fixture-user',
          ) &&
          hasGateway(startupVpn, 'vpn.example.com', 9443, manualUsername) &&
          startupState['running'] == false,
      'Starting another bridge did not import the opted-in UniVPN endpoint',
    );
    require(
      !checkedStateLogs(startupState).any(
        (entry) =>
            (entry['message'] as String).contains('forwarded.example:443'),
      ),
      'Connection logs survived a bridge restart',
    );
    await requireIniUnchanged(vpnProfile, missingUsernameIni);
    await requireIniUnchanged(unsupported, startupProfile);
    await send('setUniVpnAutoImport', {'enabled': false});
    await closeBridge();
    stdout.writeln(
      'PASS UniVPN username fallback, editing, rejection, restart and refresh; '
      'Clash detection/import, rule protection, save/export, native validation, '
      'two TCP entries, redacted in-memory logs, first-match order and EOF cleanup',
    );
  } finally {
    process?.kill();
    await replies?.cancel();
    await provider.close(force: true);
    for (final subscription in subscriptions) {
      await subscription.cancel();
    }
    await outlet.close();
    await alternate.close();
    for (final socket in accepted.toList()) {
      socket.destroy();
    }
    if (lastState != null) {
      await File(
        '${directory.path}/last-state.json',
      ).writeAsString(jsonEncode(lastState));
    }
  }
}

Future<void> requireIniUnchanged(File ini, String expected) async {
  require(
    base64Encode(await ini.readAsBytes()) ==
        base64Encode(utf8.encode(expected)),
    'RoutingStudio altered a UniVPN fixture INI',
  );
}

List<Json> checkedStateLogs(Json state) {
  final value = state['logs'];
  require(value is List, 'Bridge state did not provide a log list');
  final logs = (value as List).cast<Json>();
  const fields = ['time', 'level', 'source', 'message'];
  const nullable = ['host', 'process', 'originalAddress', 'application'];
  require(
    logs.every(
      (entry) =>
          entry.length == fields.length + nullable.length + 1 &&
          nullable.every(
            (key) =>
                entry.containsKey(key) &&
                (entry[key] == null || entry[key] is String),
          ) &&
          entry['port'] is int &&
          (entry['port'] as int) >= 0 &&
          (entry['port'] as int) <= 65535 &&
          fields.every(
            (field) =>
                entry[field] is String &&
                (entry[field] as String).trim().isNotEmpty,
          ),
    ),
    'Bridge logs must contain text fields and typed routing metadata',
  );
  final encoded = jsonEncode(logs).toLowerCase();
  const privateMarkers = [
    'fixture-private-link',
    'fixture-private-provider',
    'providerurl',
    'fixture-private-value',
    'authorization',
    'secret',
  ];
  require(
    !privateMarkers.any(encoded.contains),
    'Bridge logs exposed a private URL, credential or header',
  );
  return logs;
}

Json rule(int kind, String target, String port) => {
  'kind': kind,
  'target': target,
  'port': port,
  'policy': '办公出口',
};

Future<void> connect(
  int port,
  String destination, {
  required bool expectSuccess,
  bool verifyPayload = false,
}) async {
  final socket = await Socket.connect(
    InternetAddress.loopbackIPv4,
    port,
    timeout: const Duration(seconds: 3),
  );
  final replies = StreamIterator(
    socket.cast<List<int>>().transform(ascii.decoder),
  );
  try {
    socket.write('CONNECT $destination HTTP/1.1\r\nHost: $destination\r\n\r\n');
    final response = StringBuffer();
    do {
      require(
        await replies.moveNext().timeout(const Duration(seconds: 4)),
        'Proxy closed before responding to CONNECT $destination',
      );
      response.write(replies.current);
    } while (!response.toString().contains('\r\n\r\n'));
    final status = response.toString().split('\r\n').first;
    if (expectSuccess) {
      require(
        status.startsWith('HTTP/1.1 200 '),
        'Proxy tunnel did not connect for $destination: $status',
      );
      if (verifyPayload) {
        const payload = 'routingstudio-payload';
        socket.write(payload);
        final echoed = StringBuffer();
        while (echoed.length < payload.length) {
          require(
            await replies.moveNext().timeout(const Duration(seconds: 4)),
            'Proxy closed before relaying the payload',
          );
          echoed.write(replies.current);
        }
        require(echoed.toString() == payload, 'Tunnel payload was not relayed');
      }
    } else {
      require(
        status.startsWith('HTTP/1.1 403 ') ||
            status.startsWith('HTTP/1.1 502 '),
        'Expected explicit proxy rejection for $destination: $status',
      );
    }
  } finally {
    socket.destroy();
    await replies.cancel();
  }
}

void require(bool condition, String message) {
  if (!condition) throw StateError(message);
}
