import 'package:flutter/widgets.dart';

import 'app_state.dart';

/// 通过 [InheritedNotifier] 向子树提供 [AppState]。
///
/// 单独成文件是为了让页面只依赖这个作用域，而不是反过来依赖整个应用根，
/// 避免 `app.dart` 与页面互相 import 形成环。
class AppStateScope extends InheritedNotifier<AppState> {
  const AppStateScope({
    super.key,
    required AppState state,
    required super.child,
  }) : super(notifier: state);

  static AppState of(BuildContext context) {
    final scope = context.dependOnInheritedWidgetOfExactType<AppStateScope>();
    assert(scope != null, '未在 Widget 树中找到 AppStateScope');
    return scope!.notifier!;
  }

  static AppState? maybeOf(BuildContext context) => context
      .dependOnInheritedWidgetOfExactType<AppStateScope>()
      ?.notifier;
}
