using System.Globalization;
using System.Windows.Markup;

namespace CS2Sync.App;

/// <summary>
/// 极简本地化:以中文原文为键,英文模式下查 <see cref="Strings.En"/>,查不到就退回中文。
/// 语言在启动时确定,切换需重启。
/// </summary>
static class Loc
{
    public static bool English { get; set; }

    public static string L(string zh) => English && Strings.En.TryGetValue(zh, out var en) ? en : zh;

    public static string F(string zhFormat, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, L(zhFormat), args);
}

/// <summary>XAML 里写 <c>{app:T '中文'}</c>,加载时换成当前语言的文字(数据模板里同样有效)。</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string text) => Text = text;

    [ConstructorArgument("text")]
    public string Text { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.L(Text);
}
