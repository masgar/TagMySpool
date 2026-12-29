using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Path = Avalonia.Controls.Shapes.Path;
using static TagMySpool.L10n;

namespace TagMySpool;

public partial class MainWindow : Window
{
    private static readonly Color Accent = Color.Parse("#54E0BF");
    private static readonly IBrush AccentBrush = new SolidColorBrush(Accent);
    private static readonly IBrush DimBrush = new SolidColorBrush(Colors.White, 0.6);

    private readonly List<Filament> filaments = Filament.LoadAll();
    private List<Filament> colors = [];
    private Filament? selected;   // null finché l'utente non sceglie un colore
    private Color? wanted;        // il colore chiesto con il color picker, se usato
    private TagInfo? tag;         // l'ultimo tag letto
    private CancellationTokenSource? operation;
    private bool updating;
    private KnownTag? replacing;  // il contenuto del tag già scritto, se si chiede di sostituirlo

    public MainWindow()
    {
        InitializeComponent();
        using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon.ico")) Icon = new WindowIcon(icon!);

        ExactLabel.Text = T("Colore preciso");
        ReadText.Text = T("Read");
        WriteText.Text = T("Write");
        StopButton.Content = ConfirmCancel.Content = T("Annulla");
        ToolTip.SetTip(SettingsButton, T("Impostazioni"));
        AutomationProperties.SetName(SettingsButton, T("Impostazioni"));
        AutomationProperties.SetName(Materials, T("Materiale"));
        AutomationProperties.SetName(Picker, T("Scegli un colore"));

        var materials = filaments.Select(f => f.Material).Distinct().ToList();
        Materials.ItemsSource = materials;
        Materials.SelectionChanged += (_, _) => ShowMaterial();
        Materials.SelectedItem = materials.Contains("PLA Basic") ? "PLA Basic" : materials.FirstOrDefault();

        Picker.ColorChanged += (_, e) =>
        {
            if (updating) return;
            wanted = e.NewColor;
            Select(NearestTo(e.NewColor));
        };
        SettingsButton.Click += (_, _) => OpenSettings();
        ReadButton.Click += (_, _) => Read();
        WriteButton.Click += (_, _) => AskConfirmation();
        StopButton.Click += (_, _) => operation?.Cancel();
        ConfirmCancel.Click += (_, _) => Confirm.IsVisible = false;
        ConfirmWrite.Click += (_, _) => { Confirm.IsVisible = false; Write(replacing); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Confirm.IsVisible = false;
            if (e.Key == Key.OemComma && e.KeyModifiers == KeyModifiers.Control) OpenSettings();
        };
        Closing += (_, _) => operation?.Cancel();
        Finish(T("Pronto"));
    }

    private void ShowMaterial()
    {
        colors = filaments.Where(f => f.Material == (string?)Materials.SelectedItem).OrderBy(f => f.SortKey).ToList();
        Swatches.Children.Clear();
        foreach (var filament in colors)
        {
            var button = new Button { Tag = filament, Content = Swatch(filament) };
            button.Classes.AddRange(["flat", "swatch"]);
            ToolTip.SetTip(button, filament.Name);
            AutomationProperties.SetName(button, filament.Name);
            button.Click += (_, _) => { wanted = null; Select(filament); };
            Swatches.Children.Add(button);
        }
        Select(wanted is { } color ? NearestTo(color) : null);
    }

    private static Panel Swatch(Filament filament)
    {
        var panel = new Panel { Width = 38, Height = 38 };
        panel.Children.Add(new Ellipse { StrokeThickness = 2.5 });  // anello della selezione
        panel.Children.Add(new Ellipse
        {
            Margin = new Thickness(4), Fill = new SolidColorBrush(filament.Info.Color),
            Stroke = new SolidColorBrush(Colors.White, 0.18), StrokeThickness = 1,
        });
        if (filament.Info.IsTranslucent)
            panel.Children.Add(new Path
            {
                Data = Geometry.Parse("M6,0 C6,0 0,7 0,11 A6,6 0 0 0 12,11 C12,7 6,0 6,0 Z"),
                Width = 10, Height = 14, Stretch = Stretch.Uniform, Stroke = Brushes.Gray, StrokeThickness = 1.5,
            });
        return panel;
    }

    private Filament? NearestTo(Color color) => colors.MinBy(f => f.DistanceTo(color));

    private void Select(Filament? filament)
    {
        selected = filament;
        tag = null;
        Refresh();
    }

    /// Il nome commerciale non è sul tag: si ricava dalla raccolta
    private string? NameOf(TagInfo info)
    {
        var same = filaments.Where(f => f.Material == info.Material && f.Info.Rgba == info.Rgba).ToList();
        return (same.Find(f => f.Info.Variant == info.Variant) ?? same.FirstOrDefault())?.Name;
    }

    /// Allinea l'interfaccia allo stato
    private void Refresh()
    {
        var shown = tag ?? selected?.Info;
        PreviewTitle.Text = tag != null ? T("TAG LETTO") : T("DA SCRIVERE");
        PreviewTitle.Foreground = tag != null ? AccentBrush : DimBrush;
        PreviewTitle.Opacity = shown == null ? 0 : 1;
        PreviewSpool.Color = shown?.Color ?? Color.FromRgb(82, 82, 82);
        PreviewSpool.Width = PreviewSpool.Height = tag == null ? 210 : 150;
        PreviewName.Text = tag != null ? NameOf(tag) ?? T("Non in raccolta") : selected?.Name ?? T("Scegli un colore");
        PreviewMaterial.Text = shown?.Material;
        PreviewHex.Text = shown?.ColorHex;

        Details.Children.Clear();
        Details.RowDefinitions.Clear();
        Details.IsVisible = tag != null;
        foreach (var (label, value) in tag?.Rows ?? [])
        {
            var row = Details.RowDefinitions.Count;
            Details.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = new TextBlock { Text = label, FontSize = 12, Foreground = DimBrush, VerticalAlignment = VerticalAlignment.Center };
            var text = new SelectableTextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(name, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            Details.Children.Add(name);
            Details.Children.Add(text);
        }

        foreach (var button in Swatches.Children.OfType<Button>())
            ((Ellipse)((Panel)button.Content!).Children[0]).Stroke = button.Tag == selected ? AccentBrush : null;
        updating = true;
        Picker.Color = wanted ?? selected?.Info.Color ?? Colors.White;
        updating = false;
        Nearest.IsVisible = wanted != null;
        NearestDot.Fill = new SolidColorBrush(wanted ?? default);
        NearestText.Text = T("Più vicino disponibile: %@", selected?.Name ?? "");

        var busy = operation != null;
        StopButton.IsVisible = busy;
        ReadButton.IsEnabled = SettingsButton.IsEnabled = !busy;
        WriteButton.IsEnabled = !busy && selected != null;
        WriteButton.Classes.Set("prominent", selected != null);
    }

    private void OpenSettings()
    {
        if (operation == null && !Confirm.IsVisible) new SettingsWindow().ShowDialog(this);
    }

    private void AskConfirmation()
    {
        replacing = null;
        ShowConfirmation(T("Scrivere il tag?"), T("Scrivi"),
            T("%@ – %@\nUsa un tag CUID o FUID. Un CUID si può riscrivere, un FUID si scrive una volta sola.",
                selected!.Material, selected.Name));
    }

    /// Si sostituiscono solo i tag conosciuti, per non toccare gli originali
    private void AskReplacement(string uid)
    {
        replacing = KnownTag.Find(uid);
        if (replacing == null || selected == null)
        {
            Finish(T("Il tag contiene dati sconosciuti e potrebbe essere un originale: non è stato modificato"), error: true);
            return;
        }
        Finish(T("Il tag è già scritto"), error: true);
        ShowConfirmation(T("Il tag è già scritto"), T("Sostituisci"),
            T("Contiene %@ – %@.\nVuoi cancellarlo e scrivere %@ – %@?",
                replacing.Material, replacing.Name, selected.Material, selected.Name));
    }

    private void ShowConfirmation(string title, string action, string text)
    {
        ConfirmTitle.Text = title;
        ConfirmWrite.Content = action;
        ConfirmText.Text = text;
        Confirm.IsVisible = true;
        ConfirmCancel.Focus();
    }

    private void Finish(string message, bool error = false)
    {
        operation = null;
        Status.Text = message;
        StatusDot.Fill = error ? Brushes.Orange : AccentBrush;
        Progress.IsVisible = false;
        Refresh();
    }

    /// Esegue un'operazione fuori dal thread dell'interfaccia; restituisce il messaggio finale
    private async void Run(string message, Func<CancellationToken, string> work)
    {
        operation = new CancellationTokenSource();
        var token = operation.Token;
        tag = null;
        Status.Text = message;
        StatusDot.Fill = Brushes.Gold;
        Refresh();
        try { Finish(await Task.Run(() => work(token))); }
        catch (UsedTagException e) { AskReplacement(e.Uid); }
        catch (Exception e) { Finish(e.Message, error: true); }
    }

    private void Read() => Run(T("Avvicina il tag al lettore…"), cancel =>
    {
        var (uid, info) = Device.ReadTag(cancel);
        Dispatcher.UIThread.Invoke(() => tag = info);
        return info == null ? T("Tag vuoto (UID %@)", uid) : T("Tag letto");
    });

    /// Con old cancella prima quel tag
    private void Write(KnownTag? old)
    {
        if (selected is not { } filament) return;
        Run(T(old == null ? "Avvicina il tag vuoto e tienilo fermo…" : "Avvicina il tag al lettore…"), cancel =>
        {
            Action<double> Show(string message) => value => Dispatcher.UIThread.Post(() =>
            {
                if (operation == null) return;
                Progress.IsVisible = true;
                Progress.Value = value;
                Status.Text = message;
            });
            if (old != null)
                Device.EraseTag(old.Uid, cancel, Show(T("Cancellazione in corso, non muovere il tag…")));
            Device.WriteTag(filament.Image, cancel, Show(T("Scrittura in corso, non muovere il tag…")));
            return T("Scritto e verificato: %@ – %@", filament.Material, filament.Name);
        });
    }
}
