import 'package:flutter/material.dart';

const routingCanvas = Color(0xfff4f6fb);
const routingSurface = Colors.white;
const routingInk = Color(0xff162036);
const routingMuted = Color(0xff465670);
const routingBorder = Color(0xffdde3ef);
const routingAccent = Color(0xff3b4fcb);
const routingAccentWash = Color(0xffeef0ff);
const routingRadius = 14.0;

ThemeData routingTheme({
  Brightness brightness = Brightness.light,
  bool desktop = false,
}) {
  final dark = brightness == Brightness.dark;
  final colors =
      ColorScheme.fromSeed(
        seedColor: routingAccent,
        brightness: brightness,
      ).copyWith(
        primary: dark ? const Color(0xffb6c0ff) : routingAccent,
        onPrimary: dark ? const Color(0xff172357) : Colors.white,
        primaryContainer: dark ? const Color(0xff293463) : routingAccentWash,
        onPrimaryContainer: dark
            ? const Color(0xffe0e5ff)
            : const Color(0xff27388c),
        surface: dark ? const Color(0xff1b2336) : routingSurface,
        onSurface: dark ? const Color(0xffecf0fa) : routingInk,
        onSurfaceVariant: dark ? const Color(0xffb8c3d8) : routingMuted,
        outline: dark ? const Color(0xff8c99b4) : const Color(0xff69768f),
        outlineVariant: dark ? const Color(0xff35425d) : routingBorder,
      );
  const rounded = RoundedRectangleBorder(
    borderRadius: BorderRadius.all(Radius.circular(10)),
  );
  final buttonPadding = const EdgeInsets.symmetric(
    horizontal: 16,
    vertical: 10,
  );
  final buttonSize = Size(0, desktop ? 42 : 48);
  final theme = ThemeData(
    useMaterial3: true,
    colorScheme: colors,
    scaffoldBackgroundColor: dark ? const Color(0xff111827) : routingCanvas,
    fontFamily: desktop ? 'Segoe UI' : 'sans-serif',
    fontFamilyFallback: desktop
        ? const ['Microsoft YaHei UI', 'Noto Sans CJK SC']
        : const ['Noto Sans CJK SC', 'Noto Sans SC'],
    appBarTheme: AppBarTheme(
      backgroundColor: colors.surface,
      foregroundColor: colors.onSurface,
      surfaceTintColor: Colors.transparent,
      centerTitle: false,
    ),
    cardTheme: CardThemeData(
      margin: EdgeInsets.zero,
      color: colors.surface,
      surfaceTintColor: Colors.transparent,
      elevation: 0,
      clipBehavior: Clip.antiAlias,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(routingRadius),
        side: BorderSide(color: colors.outlineVariant),
      ),
    ),
    dialogTheme: DialogThemeData(
      backgroundColor: colors.surface,
      surfaceTintColor: Colors.transparent,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(routingRadius + 4),
      ),
    ),
    inputDecorationTheme: InputDecorationTheme(
      filled: true,
      fillColor: colors.surface,
      border: const OutlineInputBorder(
        borderRadius: BorderRadius.all(Radius.circular(10)),
      ),
      focusedBorder: OutlineInputBorder(
        borderRadius: const BorderRadius.all(Radius.circular(10)),
        borderSide: BorderSide(color: colors.primary, width: 2),
      ),
      helperMaxLines: 2,
    ),
    dividerTheme: DividerThemeData(color: colors.outlineVariant),
    switchTheme: SwitchThemeData(
      trackColor: WidgetStateProperty.resolveWith((states) {
        if (states.contains(WidgetState.disabled)) {
          return colors.surfaceContainerHighest;
        }
        return states.contains(WidgetState.selected)
            ? colors.primary
            : colors.surfaceContainerHigh;
      }),
      trackOutlineColor: WidgetStateProperty.resolveWith((states) {
        if (states.contains(WidgetState.disabled)) return colors.outlineVariant;
        if (states.contains(WidgetState.selected)) return colors.primary;
        return colors.outline;
      }),
      trackOutlineWidth: const WidgetStatePropertyAll(1.5),
      thumbColor: WidgetStateProperty.resolveWith((states) {
        if (states.contains(WidgetState.disabled)) return colors.outline;
        return states.contains(WidgetState.selected)
            ? colors.onPrimary
            : colors.onSurfaceVariant;
      }),
    ),
    filledButtonTheme: FilledButtonThemeData(
      style: FilledButton.styleFrom(
        backgroundColor: colors.primary,
        foregroundColor: colors.onPrimary,
        minimumSize: buttonSize,
        padding: buttonPadding,
        shape: rounded,
      ),
    ),
    outlinedButtonTheme: OutlinedButtonThemeData(
      style: OutlinedButton.styleFrom(
        minimumSize: buttonSize,
        padding: buttonPadding,
        shape: rounded,
      ),
    ),
  );
  final text = theme.textTheme;
  TextStyle type(
    TextStyle base,
    double size,
    double height,
    FontWeight weight,
  ) => base.copyWith(
    fontSize: size,
    height: height,
    fontWeight: weight,
    letterSpacing: 0,
    wordSpacing: 0,
    leadingDistribution: TextLeadingDistribution.even,
  );
  // 中文统一使用系统无衬线字体与明确行高，避免拉丁字距和混合字体挤压正文。
  final localizedText = text.copyWith(
    headlineSmall: type(text.headlineSmall!, 24, 1.3, FontWeight.w700),
    titleLarge: type(
      text.titleLarge!,
      desktop ? 21 : 20,
      1.35,
      FontWeight.w700,
    ),
    titleMedium: type(text.titleMedium!, 16, 1.4, FontWeight.w600),
    titleSmall: type(text.titleSmall!, 14, 1.4, FontWeight.w600),
    bodyLarge: type(text.bodyLarge!, desktop ? 15 : 16, 1.5, FontWeight.w400),
    bodyMedium: type(text.bodyMedium!, 14, 1.5, FontWeight.w400),
    bodySmall: type(text.bodySmall!, 13, 1.45, FontWeight.w400),
    labelLarge: type(
      text.labelLarge!,
      14,
      desktop ? 1.4 : 1.35,
      FontWeight.w600,
    ),
    labelMedium: type(
      text.labelMedium!,
      desktop ? 13 : 12,
      1.35,
      FontWeight.w500,
    ),
    labelSmall: type(
      text.labelSmall!,
      desktop ? 12 : 11,
      desktop ? 1.3 : 1.35,
      FontWeight.w500,
    ),
  );
  if (desktop) {
    final fieldBorder = OutlineInputBorder(
      borderRadius: const BorderRadius.all(Radius.circular(10)),
      borderSide: BorderSide(color: colors.outline),
    );
    WidgetStateProperty<BorderSide?> focusSide(
      Color focus, {
      BorderSide? rest,
    }) => WidgetStateProperty.resolveWith((states) {
      if (states.contains(WidgetState.disabled)) return null;
      return states.contains(WidgetState.focused)
          ? BorderSide(color: focus, width: 2)
          : rest;
    });
    return theme.copyWith(
      textTheme: localizedText,
      appBarTheme: theme.appBarTheme.copyWith(
        titleTextStyle: localizedText.titleLarge!.copyWith(
          color: colors.onSurface,
        ),
      ),
      inputDecorationTheme: theme.inputDecorationTheme.copyWith(
        enabledBorder: fieldBorder,
        contentPadding: const EdgeInsets.symmetric(
          horizontal: 12,
          vertical: 12,
        ),
        hintStyle: localizedText.bodyMedium!.copyWith(
          color: colors.onSurfaceVariant,
        ),
        helperStyle: localizedText.bodySmall!.copyWith(
          color: colors.onSurfaceVariant,
        ),
        errorStyle: localizedText.bodySmall!.copyWith(color: colors.error),
        errorMaxLines: 3,
      ),
      filledButtonTheme: FilledButtonThemeData(
        style: theme.filledButtonTheme.style!.copyWith(
          visualDensity: VisualDensity.standard,
          side: focusSide(colors.onSurface),
        ),
      ),
      outlinedButtonTheme: OutlinedButtonThemeData(
        style: theme.outlinedButtonTheme.style!.copyWith(
          visualDensity: VisualDensity.standard,
          side: focusSide(
            colors.primary,
            rest: BorderSide(color: colors.outline),
          ),
        ),
      ),
      textButtonTheme: TextButtonThemeData(
        style: TextButton.styleFrom(
          minimumSize: const Size(0, 40),
          padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
          shape: rounded,
          visualDensity: VisualDensity.standard,
        ).copyWith(side: focusSide(colors.primary)),
      ),
      iconButtonTheme: IconButtonThemeData(
        style: IconButton.styleFrom(
          foregroundColor: colors.onSurfaceVariant,
        ).copyWith(side: focusSide(colors.primary)),
      ),
      menuButtonTheme: MenuButtonThemeData(
        style: ButtonStyle(
          textStyle: WidgetStatePropertyAll(localizedText.labelLarge),
          side: focusSide(colors.primary),
          shape: const WidgetStatePropertyAll(rounded),
        ),
      ),
      listTileTheme: ListTileThemeData(
        contentPadding: const EdgeInsets.symmetric(horizontal: 14, vertical: 4),
        horizontalTitleGap: 10,
        minVerticalPadding: 8,
        titleTextStyle: localizedText.titleSmall!.copyWith(
          color: colors.onSurface,
        ),
        subtitleTextStyle: localizedText.bodySmall!.copyWith(
          color: colors.onSurfaceVariant,
        ),
      ),
      tooltipTheme: TooltipThemeData(
        decoration: BoxDecoration(
          color: colors.inverseSurface,
          borderRadius: BorderRadius.circular(8),
        ),
        textStyle: localizedText.bodySmall!.copyWith(
          color: colors.onInverseSurface,
        ),
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 6),
        margin: const EdgeInsets.symmetric(horizontal: 8),
      ),
    );
  }
  return theme.copyWith(
    textTheme: localizedText,
    appBarTheme: theme.appBarTheme.copyWith(
      titleTextStyle: type(text.titleLarge!, 20, 1.35, FontWeight.w600),
    ),
    listTileTheme: ListTileThemeData(
      contentPadding: const EdgeInsets.symmetric(horizontal: 16, vertical: 6),
      horizontalTitleGap: 12,
      minVerticalPadding: 10,
      titleTextStyle: localizedText.titleMedium,
      subtitleTextStyle: localizedText.bodySmall!.copyWith(
        color: colors.onSurfaceVariant,
      ),
      iconColor: colors.onSurfaceVariant,
    ),
  );
}

class RoutingSwitch extends StatelessWidget {
  const RoutingSwitch({
    super.key,
    required this.value,
    required this.onChanged,
    this.updating = false,
    this.label,
    this.tooltip,
  });

  final bool value;
  final ValueChanged<bool>? onChanged;
  final bool updating;
  final String? label;
  final String? tooltip;

  @override
  Widget build(BuildContext context) {
    final control = Semantics(
      label: label,
      value: updating ? '正在更新' : null,
      liveRegion: updating,
      child: SizedBox(
        width: 56,
        height: 48,
        child: Stack(
          alignment: Alignment.center,
          children: [
            Transform.scale(
              scale: .82,
              transformHitTests: false,
              child: Switch(
                value: value,
                onChanged: updating ? null : onChanged,
                materialTapTargetSize: MaterialTapTargetSize.padded,
              ),
            ),
            if (updating)
              const Positioned(
                right: 0,
                top: 4,
                child: SizedBox.square(
                  dimension: 12,
                  child: CircularProgressIndicator(strokeWidth: 2),
                ),
              ),
          ],
        ),
      ),
    );
    return tooltip == null
        ? control
        : Tooltip(message: tooltip!, child: control);
  }
}

class RoutingSwitchTile extends StatefulWidget {
  const RoutingSwitchTile({
    super.key,
    required this.title,
    required this.value,
    required this.onChanged,
    this.subtitle,
    this.contentPadding = EdgeInsets.zero,
  });

  final Widget title;
  final Widget? subtitle;
  final bool value;
  final Future<void> Function(bool)? onChanged;
  final EdgeInsetsGeometry contentPadding;

  @override
  State<RoutingSwitchTile> createState() => _RoutingSwitchTileState();
}

class _RoutingSwitchTileState extends State<RoutingSwitchTile> {
  bool _saving = false;

  Future<void> _toggle(bool value) async {
    if (_saving) return;
    setState(() => _saving = true);
    try {
      await widget.onChanged!(value);
    } finally {
      if (mounted) setState(() => _saving = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final available = widget.onChanged != null && !_saving;
    return MergeSemantics(
      child: ListTile(
        contentPadding: widget.contentPadding,
        title: widget.title,
        subtitle: widget.subtitle,
        onTap: available ? () => _toggle(!widget.value) : null,
        trailing: RoutingSwitch(
          value: widget.value,
          onChanged: available ? _toggle : null,
          updating: _saving,
        ),
      ),
    );
  }
}

class RoutingBrand extends StatelessWidget {
  const RoutingBrand({super.key});

  @override
  Widget build(BuildContext context) {
    final colors = Theme.of(context).colorScheme;
    return Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        DecoratedBox(
          decoration: BoxDecoration(
            color: colors.primary,
            borderRadius: BorderRadius.circular(10),
          ),
          child: SizedBox.square(
            dimension: 34,
            child: Icon(
              Icons.alt_route_rounded,
              color: colors.onPrimary,
              size: 22,
            ),
          ),
        ),
        const SizedBox(width: 10),
        const Flexible(
          child: Text(
            'RoutingStudio',
            overflow: TextOverflow.ellipsis,
            style: TextStyle(
              fontSize: 18,
              fontWeight: FontWeight.w800,
              letterSpacing: -.35,
            ),
          ),
        ),
      ],
    );
  }
}

class RoutingIconTile extends StatelessWidget {
  const RoutingIconTile(this.icon, {super.key, this.size = 40});

  final IconData icon;
  final double size;

  @override
  Widget build(BuildContext context) {
    final colors = Theme.of(context).colorScheme;
    return DecoratedBox(
      decoration: BoxDecoration(
        color: colors.primaryContainer,
        borderRadius: BorderRadius.circular(10),
      ),
      child: SizedBox.square(
        dimension: size,
        child: Icon(icon, color: colors.onPrimaryContainer, size: size * .53),
      ),
    );
  }
}

class ClashImportReview extends StatelessWidget {
  const ClashImportReview({
    required this.outlets,
    required this.replacing,
    this.rules,
    super.key,
  });

  final int outlets;
  final int? rules;
  final bool replacing;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final colors = theme.colorScheme;
    final count = rules;
    final summary = '$outlets 个代理出口${count == null ? '' : ' · $count 条规则'}';
    return Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        DecoratedBox(
          decoration: BoxDecoration(
            color: colors.primaryContainer,
            borderRadius: BorderRadius.circular(12),
          ),
          child: Padding(
            padding: const EdgeInsets.all(14),
            child: Row(
              children: [
                Icon(
                  Icons.fact_check_outlined,
                  size: 22,
                  color: colors.onPrimaryContainer,
                ),
                const SizedBox(width: 10),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        '导入摘要',
                        style: theme.textTheme.labelMedium?.copyWith(
                          color: colors.onPrimaryContainer,
                        ),
                      ),
                      const SizedBox(height: 3),
                      Text(
                        summary,
                        style: theme.textTheme.titleMedium?.copyWith(
                          color: colors.onPrimaryContainer,
                          fontWeight: FontWeight.w700,
                        ),
                      ),
                    ],
                  ),
                ),
              ],
            ),
          ),
        ),
        const SizedBox(height: 12),
        Text(
          replacing
              ? '确认后只替换 RoutingStudio 内的配置。'
              : '确认后只在 RoutingStudio 中使用此配置。',
          style: theme.textTheme.bodyMedium,
        ),
        const SizedBox(height: 4),
        Text(
          '不修改原文件，不显示凭据，也不会自动连接。',
          style: theme.textTheme.bodySmall?.copyWith(
            color: colors.onSurfaceVariant,
          ),
        ),
      ],
    );
  }
}
