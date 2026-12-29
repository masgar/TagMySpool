using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using static TagMySpool.L10n;

namespace TagMySpool;

public sealed class SettingsWindow : Window
{
    private sealed record Choice(string Port, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly ComboBox ports = new() { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private List<Choice> choices = [];
    private bool updating;

    public SettingsWindow()
    {
        Title = T("Impostazioni");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#171C26"));
        hint.Classes.Add("dim");
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 10,
            Children = { new TextBlock { Text = T("Porta seriale") }, ports, hint },
        };

        ports.SelectionChanged += (_, _) =>
        {
            if (updating || ports.SelectedItem is not Choice choice) return;
            Preferences.Port = choice.Port;
            Update();
        };
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) Close(); };
        refresh.Tick += (_, _) => Update();
        Opened += (_, _) => refresh.Start();
        Closed += (_, _) => refresh.Stop();
        Update();
    }

    private void Update()
    {
        var saved = Preferences.Port;
        var available = Ports.Available();
        var esp32 = Ports.Esp32();
        List<Choice> current = [new("", T("Automatica"))];
        if (saved != "" && !available.Contains(saved)) current.Add(new(saved, T("%@ (non collegata)", saved)));
        // Prima le porte dell'ESP32
        current.AddRange(available.OrderBy(p => !esp32.Contains(p)).Select(p => new Choice(p, esp32.Contains(p) ? $"{p} – ESP32" : p)));

        updating = true;
        if (!current.SequenceEqual(choices)) ports.ItemsSource = choices = current;
        ports.SelectedItem = choices.Find(c => c.Port == saved);
        updating = false;

        hint.Text = saved != "" ? T("Il nome può cambiare se sposti il cavo su un'altra porta USB.")
            : esp32.Count > 0 ? T("Verrà usata %@.", esp32[0])
            : T("ESP32 non trovato: collega il cavo USB");
    }
}
