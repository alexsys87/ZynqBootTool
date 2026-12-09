using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using Wpf.Ui.Appearance;

namespace ZynqBootTool.App.Views.Controls;

/// <summary>
/// Read-only view of a unified diff or of <c>ByteDiff.HexDump</c> output: removed lines red, added lines green,
/// hunk headers and "^^" markers in an accent colour.
/// </summary>
public sealed class DiffView : TextEditor
{
    public static readonly DependencyProperty DiffTextProperty = DependencyProperty.Register(
        nameof(DiffText), typeof(string), typeof(DiffView), new PropertyMetadata("", (d, e) => ((DiffView)d).Text = (string?)e.NewValue ?? ""));

    public DiffView()
    {
        IsReadOnly = true;
        ShowLineNumbers = false;
        WordWrap = false;
        HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        SetResourceReference(FontFamilyProperty, "CodeFont");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        Background = Brushes.Transparent;
        TextArea.TextView.LineTransformers.Add(new Colorizer());
        ApplicationThemeManager.Changed += (_, _) => TextArea.TextView.Redraw();
    }

    public string DiffText
    {
        get => (string)GetValue(DiffTextProperty);
        set => SetValue(DiffTextProperty, value);
    }

    private sealed class Colorizer : DocumentColorizingTransformer
    {
        private static readonly Brush RemovedBack = Frozen(Color.FromArgb(0x40, 0xE0, 0x40, 0x40));
        private static readonly Brush AddedBack = Frozen(Color.FromArgb(0x40, 0x30, 0xB0, 0x50));
        private static readonly Brush AccentDark = Frozen(Color.FromRgb(0x6C, 0xB6, 0xFF));
        private static readonly Brush AccentLight = Frozen(Color.FromRgb(0x00, 0x5A, 0xB4));
        private static readonly Brush MarkDark = Frozen(Color.FromRgb(0xFF, 0x7B, 0x72));
        private static readonly Brush MarkLight = Frozen(Color.FromRgb(0xC0, 0x20, 0x20));

        private static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0)
            {
                return;
            }

            string text = CurrentContext.Document.GetText(line);
            bool dark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
            if (text.StartsWith("@@", StringComparison.Ordinal) || text.StartsWith("+++", StringComparison.Ordinal) ||
                text.StartsWith("---", StringComparison.Ordinal) || text.StartsWith('…'))
            {
                ChangeLinePart(line.Offset, line.EndOffset, e => e.TextRunProperties.SetForegroundBrush(dark ? AccentDark : AccentLight));
            }
            else if (text[0] == '-')
            {
                ChangeLinePart(line.Offset, line.EndOffset, e => e.BackgroundBrush = RemovedBack);
            }
            else if (text[0] == '+')
            {
                ChangeLinePart(line.Offset, line.EndOffset, e => e.BackgroundBrush = AddedBack);
            }
            else if (text.Contains('^', StringComparison.Ordinal) && text.Trim().Replace("^", "", StringComparison.Ordinal).Trim().Length == 0)
            {
                ChangeLinePart(line.Offset, line.EndOffset, e => e.TextRunProperties.SetForegroundBrush(dark ? MarkDark : MarkLight));
            }
        }
    }
}
