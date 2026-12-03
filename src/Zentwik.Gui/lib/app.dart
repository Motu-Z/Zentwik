import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import 'l10n/ui_strings.dart';
import 'shell/shell.dart';
import 'state/app_scope.dart';
import 'state/app_state.dart';

export 'state/app_scope.dart';

/// 强调色名 → 种子色。名字与 `settings.accent` 的取值一致。
const Map<String, Color> _accentSeeds = {
  'blue': Color(0xFF2F6FED),
  'teal': Color(0xFF118C7E),
  'green': Color(0xFF2E8B4F),
  'amber': Color(0xFFB4761A),
  'red': Color(0xFFC0392B),
  'purple': Color(0xFF7B4FD1),
};

/// 应用根：按设置切换明暗与强调色，并把系统强调色作为兜底种子。
class ZentwikApp extends StatelessWidget {
  const ZentwikApp({super.key, required this.state, this.systemAccent});

  final AppState state;
  final Color? systemAccent;

  Color get _seed {
    final accent = state.settings?.accent;
    if (accent != null && _accentSeeds.containsKey(accent)) {
      return _accentSeeds[accent]!;
    }
    return systemAccent ?? _accentSeeds['blue']!;
  }

  ThemeMode get _mode => switch (state.settings?.theme) {
    'light' => ThemeMode.light,
    'dark' => ThemeMode.dark,
    _ => ThemeMode.system,
  };

  @override
  Widget build(BuildContext context) {
    return AppStateScope(
      state: state,
      child: AnimatedBuilder(
        animation: state,
        builder: (context, _) {
          final seed = _seed;
          return PrismApp(
            title: 'Zentwik',
            theme: ThemeData(
              colorScheme: ColorScheme.fromSeed(
                seedColor: seed,
                brightness: Brightness.light,
                style: ColorStyle.soft,
              ),
            ),
            darkTheme: ThemeData(
              colorScheme: ColorScheme.fromSeed(
                seedColor: seed,
                brightness: Brightness.dark,
                style: ColorStyle.soft,
              ),
            ),
            themeMode: _mode,
            locale: const Locale('zh', 'CN'),
            supportedLocales: const [Locale('zh', 'CN')],
            localizationsDelegates: const [ZentwikUiLocalizations.delegate],
            builder: (context, child) {
              final size = MediaQuery.sizeOf(context);
              return ViewScope(
                size: size,
                isMobile: size.width < 900,
                child: child!,
              );
            },
            home: const ShellPage(),
          );
        },
      ),
    );
  }
}
