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
