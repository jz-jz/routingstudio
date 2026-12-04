import 'package:flutter/material.dart';

const routingCanvas = Color(0xfff4f6fb);
const routingSurface = Colors.white;
const routingInk = Color(0xff162036);
const routingMuted = Color(0xff526078);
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
  final buttonSize = Size(0, desktop ? 43 : 48);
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
  if (desktop) return theme;
  final text = theme.textTheme;
  TextStyle mobileType(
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
  return theme.copyWith(
    textTheme: text.copyWith(
      headlineSmall: mobileType(text.headlineSmall!, 24, 1.3, FontWeight.w700),
      titleLarge: mobileType(text.titleLarge!, 20, 1.35, FontWeight.w700),
      titleMedium: mobileType(text.titleMedium!, 16, 1.4, FontWeight.w600),
      titleSmall: mobileType(text.titleSmall!, 14, 1.4, FontWeight.w600),
      bodyLarge: mobileType(text.bodyLarge!, 16, 1.5, FontWeight.w400),
      bodyMedium: mobileType(text.bodyMedium!, 14, 1.5, FontWeight.w400),
      bodySmall: mobileType(text.bodySmall!, 13, 1.45, FontWeight.w400),
      labelLarge: mobileType(text.labelLarge!, 14, 1.35, FontWeight.w600),
      labelMedium: mobileType(text.labelMedium!, 12, 1.35, FontWeight.w500),
      labelSmall: mobileType(text.labelSmall!, 11, 1.35, FontWeight.w500),
    ),
    appBarTheme: theme.appBarTheme.copyWith(
      titleTextStyle: mobileType(text.titleLarge!, 20, 1.35, FontWeight.w600),
    ),
    listTileTheme: ListTileThemeData(
      contentPadding: const EdgeInsets.symmetric(horizontal: 16, vertical: 6),
      horizontalTitleGap: 12,
      minVerticalPadding: 10,
      titleTextStyle: mobileType(text.titleMedium!, 16, 1.4, FontWeight.w600),
      subtitleTextStyle: mobileType(
        text.bodySmall!,
        13,
        1.45,
        FontWeight.w400,
      ).copyWith(color: colors.onSurfaceVariant),
      iconColor: colors.onSurfaceVariant,
    ),
  );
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
