using System;
using System.Globalization;
using System.Windows.Data;

namespace HD2ModManager.Views
{
    // 作用：把多行备注压成单行（取第一段非空文本），给固定 48px 高的列表行用。
    // 行的说明文字按"单行 + 右侧省略"排版，备注里的换行会让 TextBlock 变成多行，
    // 撑高整格文字，把标题顶出行外被裁掉（TextWrapping=NoWrap 挡不住 \n）。
    public sealed class FirstLineTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string text || string.IsNullOrWhiteSpace(text)) return string.Empty;

            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0) return trimmed;
            }

            return string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
