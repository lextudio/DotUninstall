using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DotNetUninstall.Presentation.Controls;

/// <summary>Soft "label value" chip, optionally ending in a link icon. See the XAML for the intent.</summary>
public sealed partial class KeyValueChip : UserControl
{
    public KeyValueChip()
    {
        InitializeComponent();
    }

    public string? Label
    {
        get => (string?)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(KeyValueChip), new PropertyMetadata(null));

    public string? Value
    {
        get => (string?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(string), typeof(KeyValueChip), new PropertyMetadata(null));

    /// <summary>Reference link opened by the trailing icon; the icon is hidden when this is empty.</summary>
    public string? LinkUrl
    {
        get => (string?)GetValue(LinkUrlProperty);
        set => SetValue(LinkUrlProperty, value);
    }

    public static readonly DependencyProperty LinkUrlProperty =
        DependencyProperty.Register(nameof(LinkUrl), typeof(string), typeof(KeyValueChip), new PropertyMetadata(null, OnLinkChanged));

    public string? LinkToolTip
    {
        get => (string?)GetValue(LinkToolTipProperty);
        set => SetValue(LinkToolTipProperty, value);
    }

    public static readonly DependencyProperty LinkToolTipProperty =
        DependencyProperty.Register(nameof(LinkToolTip), typeof(string), typeof(KeyValueChip), new PropertyMetadata("Learn more", OnLinkChanged));

    private static void OnLinkChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not KeyValueChip chip) return;
        chip.LinkButton.Visibility = string.IsNullOrWhiteSpace(chip.LinkUrl) ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(chip.LinkButton, chip.LinkToolTip);
    }

    private async void OnLinkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Uri.TryCreate(LinkUrl, UriKind.Absolute, out var uri))
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
        }
        catch
        {
            // Opening a link is best effort.
        }
    }
}
