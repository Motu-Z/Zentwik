import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

/// 页面里反复出现的几种块，集中在这里，避免每页各写一套。
class SectionCard extends StatelessWidget {
  const SectionCard({
    super.key,
    required this.title,
    required this.child,
    this.subtitle,
    this.actions = const [],
  });

  final String title;
  final String? subtitle;
  final List<Widget> actions;
  final Widget child;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(title, style: AppTextStyle.headline.of(context)),
                      if (subtitle != null)
                        Padding(
                          padding: const EdgeInsets.only(top: 2),
                          child: Text(
                            subtitle!,
                            style: AppTextStyle.caption1.of(
                              context,
                            ).copyWith(color: colorScheme.onSurfaceVariant),
                          ),
                        ),
                    ],
                  ),
                ),
                for (final action in actions) ...[
                  const SizedBox(width: 8),
                  action,
                ],
              ],
            ),
            const SizedBox(height: 12),
            child,
          ],
        ),
      ),
    );
  }
}

/// 一行「标签 — 值」，值可选中复制。
class KeyValueRow extends StatelessWidget {
  const KeyValueRow({
    super.key,
    required this.label,
    required this.value,
    this.labelWidth = 150,
    this.valueColor,
  });

  final String label;
  final String value;
  final double labelWidth;
  final Color? valueColor;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 3),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SizedBox(
            width: labelWidth,
            child: Text(
              label,
              style: AppTextStyle.footnote.of(
                context,
              ).copyWith(color: colorScheme.onSurfaceVariant),
            ),
          ),
          Expanded(
            child: SelectableText(
              value,
              style: AppTextStyle.footnote.of(
                context,
              ).copyWith(color: valueColor),
            ),
          ),
        ],
      ),
    );
  }
}

/// 数字输入框，只吃数字与负号。
class NumberField extends StatelessWidget {
  const NumberField({
    super.key,
    required this.controller,
    this.width = 110,
    this.hint,
    this.enabled = true,
    this.onSubmitted,
  });

  final TextEditingController controller;
  final double width;
  final String? hint;
  final bool enabled;
  final VoidCallback? onSubmitted;

  @override
  Widget build(BuildContext context) {
    return SizedBox(
      width: width,
      child: TextField(
        controller: controller,
        enabled: enabled,
        keyboardType: const TextInputType.numberWithOptions(signed: true),
        inputFormatters: [
          FilteringTextInputFormatter.allow(RegExp(r'^-?\d*')),
        ],
        decoration: InputDecoration(hintText: hint),
        onSubmitted: (_) => onSubmitted?.call(),
      ),
    );
  }
}

/// 提示条：成功/失败/警告统一外观，失败必须带原因。
class NoticeBar extends StatelessWidget {
  const NoticeBar({
    super.key,
    required this.message,
    this.isError = false,
    this.onDismiss,
  });

  final String message;
  final bool isError;
  final VoidCallback? onDismiss;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final color = isError ? colorScheme.error : colorScheme.primary;
    return Container(
      margin: const EdgeInsets.only(bottom: 12),
      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
      decoration: BoxDecoration(
        color: color.withValues(alpha: 0.12),
        borderRadius: BorderRadius.circular(10),
        border: Border.all(color: color.withValues(alpha: 0.4)),
      ),
      child: Row(
        children: [
          Expanded(
            child: Text(
              message,
              style: AppTextStyle.footnote.of(context).copyWith(color: color),
            ),
          ),
          if (onDismiss != null)
            TextButton(onPressed: onDismiss, child: const Text('知道了')),
        ],
      ),
    );
  }
}

/// 空状态：一句话说明「为什么这里没东西」，不留白。
class EmptyHint extends StatelessWidget {
  const EmptyHint({super.key, required this.text});

  final String text;

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 12),
      child: Text(
        text,
        style: AppTextStyle.footnote.of(
          context,
        ).copyWith(color: context.colorScheme.onSurfaceVariant),
      ),
    );
  }
}

int? parseIntOrNull(String text) => int.tryParse(text.trim());
