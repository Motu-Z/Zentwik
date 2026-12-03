import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

/// prism_ui 组件自带的界面文案。
///
/// 组件库里 `UiLocalizations` 是抽象类，由宿主应用提供实现并注册 delegate。
/// 文案集中在这里，界面代码不硬编码。
class ZentwikUiLocalizations implements UiLocalizations {
  const ZentwikUiLocalizations();

  static const LocalizationsDelegate<UiLocalizations> delegate =
      _ZentwikUiLocalizationsDelegate();

  @override
  String get back => '返回';

  @override
  String get cancel => '取消';

  @override
  String get clearSearch => '清空搜索';

  @override
  String get close => '关闭';

  @override
  String get copy => '复制';

  @override
  String get cut => '剪切';

  @override
  String get dialog => '对话框';

  @override
  String get hidePassword => '隐藏密码';

  @override
  String get more => '更多';

  @override
  String get noSearchResults => '没有匹配结果';

  @override
  String get paste => '粘贴';

  @override
  String get reset => '重置';

  @override
  String get select => '选择';

  @override
  String get search => '搜索';

  @override
  String get selectAll => '全选';

  @override
  String get showLess => '收起';

  @override
  String get showMore => '展开';

  @override
  String get showPassword => '显示密码';

  @override
  String get sort => '排序';

  @override
  String get submit => '确定';
}

class _ZentwikUiLocalizationsDelegate
    extends LocalizationsDelegate<UiLocalizations> {
  const _ZentwikUiLocalizationsDelegate();

  @override
  bool isSupported(Locale locale) => locale.languageCode == 'zh';

  @override
  Future<UiLocalizations> load(Locale locale) async =>
      const ZentwikUiLocalizations();

  @override
  bool shouldReload(_ZentwikUiLocalizationsDelegate old) => false;
}
