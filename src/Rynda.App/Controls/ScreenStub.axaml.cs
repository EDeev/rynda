using Avalonia;
using Avalonia.Controls;

namespace Rynda.App.Controls;

public partial class ScreenStub : UserControl
{
    public static readonly StyledProperty<string?> KindProperty = AvaloniaProperty.Register<ScreenStub, string?>(nameof(Kind));

    public ScreenStub() => InitializeComponent();

    /* Имя значка раздела (Servers, Bell, …) */
    public string? Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KindProperty) this.FindControl<Icon>("Glyph")!.Kind = Kind;
    }
}
