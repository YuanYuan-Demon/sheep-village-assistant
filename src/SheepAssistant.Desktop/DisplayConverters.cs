using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public sealed class AccountStateConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not AccountProfile p) return "";
        if (values[1] is IReadOnlySet<Guid> ready && ready.Contains(p.Id)) return "已登录";
        return p.ExpectedUid.Length == 0 ? "待绑定" : "未登录";
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class LogConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string line) return "";
        bool timed = line.Length >= 10 && line[2] == ':' && line[5] == ':' && line[8] == ' ';
        if (parameter is "Time") return timed ? line[..8] : "";
        var message = timed ? line[10..] : line;
        if (parameter is not "Color") return message;
        if (message.Contains("失败") || message.Contains("异常") || message.Contains("错误") || message.Contains("无法")) return Brushes.IndianRed;
        if (message.Contains("请先") || message.Contains("未完成") || message.Contains("超时") || message.Contains("跳过 ")) return Brushes.DarkGoldenrod;
        if (message.Contains("成功") || message.Contains("已确认") || message.Contains("完成")) return Brushes.SeaGreen;
        return Brushes.LightSlateGray;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
