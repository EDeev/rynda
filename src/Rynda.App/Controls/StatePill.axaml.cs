using Avalonia;
using Avalonia.Controls;
using Rynda.App.Services;

namespace Rynda.App.Controls;

public partial class StatePill : UserControl
{
    public static readonly StyledProperty<ConnectionState> StateProperty =
        AvaloniaProperty.Register<StatePill, ConnectionState>(nameof(State));

    /* Демо-режим: вместо «В сети» — «Демо» */
    public static readonly StyledProperty<bool> IsDemoProperty =
        AvaloniaProperty.Register<StatePill, bool>(nameof(IsDemo));

    public bool IsDemo { get => GetValue(IsDemoProperty); set => SetValue(IsDemoProperty, value); }

    /* Открыт снимок .rynda: вместо «В сети» — «Снимок» */
    public static readonly StyledProperty<bool> IsSnapshotProperty =
        AvaloniaProperty.Register<StatePill, bool>(nameof(IsSnapshot));

    public bool IsSnapshot { get => GetValue(IsSnapshotProperty); set => SetValue(IsSnapshotProperty, value); }

    public StatePill()
    {
        InitializeComponent();
        Apply();
    }

    public ConnectionState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StateProperty || change.Property == IsDemoProperty || change.Property == IsSnapshotProperty) Apply();
    }

    void Apply()
    {
        var pill = this.FindControl<Border>("Pill")!;
        pill.Classes.Set("bad", State == ConnectionState.Problem);
        pill.Classes.Set("off", State == ConnectionState.Offline);
        this.FindControl<TextBlock>("Label")!.Text = IsSnapshot ? Tr("Снимок") : IsDemo ? Tr("Демо") : State switch
        {
            ConnectionState.Problem => Tr("Есть сбой"),
            ConnectionState.Offline => Tr("Нет связи"),
            _ => Tr("В сети"),
        };
    }
}
