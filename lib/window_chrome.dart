import 'dart:async';
import 'dart:ui' show PointerDeviceKind;

import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

const _channel = MethodChannel('routingstudio/window_chrome');

bool get _hasWindowChrome =>
    !kIsWeb && defaultTargetPlatform == TargetPlatform.windows;

void _windowAction(String method) =>
    unawaited(_channel.invokeMethod<void>(method));

class WindowDragRegion extends StatelessWidget {
  const WindowDragRegion({super.key, required this.child});

  final Widget child;

  @override
  Widget build(BuildContext context) {
    if (!_hasWindowChrome) return child;
    return GestureDetector(
      behavior: HitTestBehavior.opaque,
      supportedDevices: const {PointerDeviceKind.mouse},
      excludeFromSemantics: true,
      onPanStart: (_) => _windowAction('startDrag'),
      onDoubleTap: () => _windowAction('toggleMaximize'),
      child: child,
    );
  }
}

class WindowCaptionButtons extends StatefulWidget {
  const WindowCaptionButtons({super.key, this.running});

  final bool? running;

  @override
  State<WindowCaptionButtons> createState() => _WindowCaptionButtonsState();
}

class _WindowCaptionButtonsState extends State<WindowCaptionButtons> {
  late final bool _enabled = _hasWindowChrome;
  bool? _maximized;

  @override
  void initState() {
    super.initState();
    if (!_enabled) return;
    _channel.setMethodCallHandler(_handleWindowEvent);
    unawaited(_readWindowState());
    _syncTrayState();
  }

  @override
  void didUpdateWidget(covariant WindowCaptionButtons oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.running != widget.running) _syncTrayState();
  }

  void _syncTrayState() {
    if (!_enabled || widget.running == null) return;
    unawaited(
      _channel.invokeMethod<void>('setTrayState', {'running': widget.running}),
    );
  }

  Future<void> _readWindowState() async {
    final maximized = await _channel.invokeMethod<bool>('isMaximized');
    // 等待初始结果时，窗口也可能已经发来更新的状态。
    if (mounted && _maximized == null && maximized != null) {
      setState(() => _maximized = maximized);
    }
  }

  Future<void> _handleWindowEvent(MethodCall call) async {
    if (call.method != 'maximizedChanged') {
      throw MissingPluginException(call.method);
    }
    if (mounted) setState(() => _maximized = call.arguments as bool);
  }

  @override
  void dispose() {
    if (_enabled) _channel.setMethodCallHandler(null);
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    if (!_enabled) return const SizedBox.shrink();
    final colors = Theme.of(context).colorScheme;
    final maximizeIcon = _maximized == true
        ? Icons.filter_none_rounded
        : Icons.crop_square_rounded;
    final maximizeLabel = _maximized == true ? '还原窗口' : '最大化窗口';
    return Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        _button(Icons.horizontal_rule_rounded, '最小化窗口', 'minimize'),
        _button(maximizeIcon, maximizeLabel, 'toggleMaximize'),
        _button(
          Icons.close_rounded,
          '收进托盘（不会退出）',
          'close',
          style: IconButton.styleFrom(overlayColor: colors.error),
        ),
      ],
    );
  }

  Widget _button(
    IconData icon,
    String tooltip,
    String method, {
    ButtonStyle? style,
  }) => SizedBox(
    width: 36,
    height: 40,
    child: IconButton(
      tooltip: tooltip,
      icon: Icon(icon),
      iconSize: 16,
      padding: EdgeInsets.zero,
      style: style,
      onPressed: () => _windowAction(method),
    ),
  );
}

class WindowExitButton extends StatelessWidget {
  const WindowExitButton({super.key, required this.enabled});

  final bool enabled;

  @override
  Widget build(BuildContext context) {
    if (!_hasWindowChrome) return const SizedBox.shrink();
    return TextButton.icon(
      key: const ValueKey('exit-program'),
      style: TextButton.styleFrom(
        foregroundColor: Theme.of(context).colorScheme.error,
      ),
      onPressed: enabled ? () => _windowAction('exit') : null,
      icon: const Icon(Icons.logout_rounded, size: 18),
      label: const Text('退出程序'),
    );
  }
}
