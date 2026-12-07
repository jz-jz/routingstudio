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
  final _menuFocus = FocusNode(debugLabel: '窗口菜单');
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
    _menuFocus.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    if (!_enabled) return const SizedBox.shrink();
    final maximized = _maximized == true;
    final colors = Theme.of(context).colorScheme;
    final maximizeIcon = maximized
        ? Icons.filter_none_rounded
        : Icons.crop_square_rounded;
    final maximizeLabel = maximized ? '还原窗口' : '最大化窗口';
    return Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        MenuAnchor(
          childFocusNode: _menuFocus,
          alignmentOffset: const Offset(0, 4),
          style: MenuStyle(
            alignment: AlignmentDirectional.bottomEnd,
            minimumSize: const WidgetStatePropertyAll(Size(180, 0)),
            padding: const WidgetStatePropertyAll(EdgeInsets.all(5)),
            backgroundColor: WidgetStatePropertyAll(colors.surface),
            surfaceTintColor: const WidgetStatePropertyAll(Colors.transparent),
            elevation: const WidgetStatePropertyAll(5),
            shape: WidgetStatePropertyAll(
              RoundedRectangleBorder(
                borderRadius: BorderRadius.circular(11),
                side: BorderSide(color: colors.outlineVariant),
              ),
            ),
          ),
          builder: (context, controller, _) => Semantics(
            expanded: controller.isOpen,
            child: SizedBox(
              width: 36,
              height: 40,
              child: IconButton(
                focusNode: _menuFocus,
                tooltip: '窗口菜单',
                iconSize: 19,
                padding: EdgeInsets.zero,
                style: IconButton.styleFrom(
                  backgroundColor: controller.isOpen
                      ? colors.primaryContainer
                      : null,
                  foregroundColor: controller.isOpen ? colors.primary : null,
                ),
                onPressed: () =>
                    controller.isOpen ? controller.close() : controller.open(),
                icon: const Icon(Icons.more_horiz_rounded),
              ),
            ),
          ),
          menuChildren: [
            Tooltip(
              message: '双击托盘图标可恢复窗口。',
              child: _menuItem(
                Icons.system_update_alt_rounded,
                '最小化到托盘',
                'minimize',
                colors.onSurface,
                autofocus: true,
              ),
            ),
            _menuItem(
              maximizeIcon,
              maximizeLabel,
              'toggleMaximize',
              colors.onSurface,
            ),
            Divider(
              height: 9,
              indent: 5,
              endIndent: 5,
              color: colors.outlineVariant,
            ),
            _menuItem(Icons.logout_rounded, '退出程序', 'exit', colors.error),
          ],
        ),
        _button(Icons.horizontal_rule_rounded, '最小化到托盘', 'minimize'),
        _button(maximizeIcon, maximizeLabel, 'toggleMaximize'),
        _button(
          Icons.close_rounded,
          '关闭到托盘',
          'close',
          style: IconButton.styleFrom(overlayColor: colors.error),
        ),
      ],
    );
  }

  Widget _menuItem(
    IconData icon,
    String label,
    String method,
    Color color, {
    bool autofocus = false,
  }) => MenuItemButton(
    autofocus: autofocus,
    leadingIcon: Icon(icon, size: 17),
    style: ButtonStyle(
      minimumSize: const WidgetStatePropertyAll(Size(0, 36)),
      padding: const WidgetStatePropertyAll(
        EdgeInsets.symmetric(horizontal: 10),
      ),
      tapTargetSize: MaterialTapTargetSize.shrinkWrap,
      visualDensity: VisualDensity.standard,
      foregroundColor: WidgetStatePropertyAll(color),
      iconColor: WidgetStatePropertyAll(color),
      overlayColor: WidgetStateProperty.resolveWith((states) {
        if (states.contains(WidgetState.focused)) {
          return color.withValues(alpha: .14);
        }
        if (states.contains(WidgetState.hovered) ||
            states.contains(WidgetState.pressed)) {
          return color.withValues(alpha: .08);
        }
        return null;
      }),
      shape: const WidgetStatePropertyAll(
        RoundedRectangleBorder(
          borderRadius: BorderRadius.all(Radius.circular(7)),
        ),
      ),
    ),
    onPressed: () => _windowAction(method),
    child: Text(label),
  );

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
