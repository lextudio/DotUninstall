using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DotNetUninstall.Presentation.Controls;

/// <summary>
/// A single-segment badge. Unlike <see cref="TwoPartBadge"/> there is no label/value split, so the
/// text is exposed as a property and rendered by the control's own template.
/// </summary>
public sealed partial class SingleBadge : UserControl
{
    public SingleBadge()
    {
        InitializeComponent();
    }

    /// <summary>Text shown inside the badge.</summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(SingleBadge), new PropertyMetadata(null));

    /// <summary>Upper bound for the text width before it is trimmed.</summary>
    public double MaxTextWidth
    {
        get => (double)GetValue(MaxTextWidthProperty);
        set => SetValue(MaxTextWidthProperty, value);
    }

    public static readonly DependencyProperty MaxTextWidthProperty =
        DependencyProperty.Register(nameof(MaxTextWidth), typeof(double), typeof(SingleBadge), new PropertyMetadata(260d));
}
