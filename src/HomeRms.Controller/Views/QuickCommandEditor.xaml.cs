using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

/// <summary>Editor for a device's custom quick commands (HTTP or SSH). Works on copies; Save writes them to the profile.</summary>
public partial class QuickCommandEditor : UserControl
{
    private sealed class HeaderRow
    {
        public required Grid Root { get; init; }
        public required TextBox Name { get; init; }
        public required TextBox Plain { get; init; }
        public required PasswordBox Secret { get; init; }
        public required CheckBox IsSecret { get; init; }
        /// <summary>The saved secret value, kept when the password box is left empty.</summary>
        public string SavedProtected { get; init; } = "";
    }

    private NetworkDeviceProfile? _profile;
    private Action? _save;
    private readonly List<CustomQuickCommand> _commands = [];
    private CustomQuickCommand? _current;
    private readonly List<HeaderRow> _headers = [];
    private bool _loading;

    public event Action? Closed;
    public event Action<CustomQuickCommand>? RunRequested;

    public QuickCommandEditor()
    {
        InitializeComponent();
        foreach (var m in QuickRequests.Methods) MethodCombo.Items.Add(m);
        MethodCombo.SelectedIndex = 0;
    }

    public void Open(NetworkDeviceProfile profile, Action save, string? selectId = null, QuickCommandKind? newKind = null)
    {
        _profile = profile;
        _save = save;
        _commands.Clear();
        _commands.AddRange(profile.QuickCommands.Select(c => c.Clone()));
        DeviceText.Text = $"{profile.DisplayTitle} · {profile.Subtitle}";
        BaseText.Text = L.T("Sent to {0} (the device's own address only).", profile.Subtitle);
        SshUserInput.Text = profile.SshUser;
        SshPortInput.Text = profile.SshPort.ToString(CultureInfo.InvariantCulture);
        SshKeyInput.Text = profile.SshKeyPath;
        SshPasswordInput.Password = "";
        SshPasswordHint.Text = profile.HasSshPassword
            ? L.T("A password is saved (encrypted). Type a new one to replace it, or leave it empty to keep it.")
            : L.T("Password (optional with a key file). Stored encrypted for your Windows account.");
        SshHostKeyText.Text = profile.SshHostKey.Length > 0 ? L.T("Pinned host key: {0}", profile.SshHostKey) : L.T("The host key is pinned on the first connection.");
        ErrorText.Visibility = Visibility.Collapsed;
        RefreshList();
        if (newKind is { } k) New(k);
        else Select(_commands.FirstOrDefault(c => c.Id == selectId) ?? _commands.FirstOrDefault());
    }

    private void RefreshList()
    {
        CommandList.ItemsSource = null;
        CommandList.ItemsSource = _commands;
    }

    private void Select(CustomQuickCommand? c)
    {
        _current = c;
        var has = c is not null;
        EditorPanel.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        SaveBtn.IsEnabled = RunBtn.IsEnabled = DeleteBtn.IsEnabled = has;
        if (c is null) return;
        _loading = true;
        CommandList.SelectedItem = c;
        NameInput.Text = c.Name;
        HttpChip.IsChecked = c.Kind == QuickCommandKind.Http;
        SshChip.IsChecked = c.Kind == QuickCommandKind.Ssh;
        MethodCombo.SelectedItem = QuickRequests.Methods.Contains(c.Method) ? c.Method : "GET";
        PathInput.Text = c.Path;
        BodyInput.Text = c.Body;
        ContentTypeInput.Text = c.ContentType;
        SshCommandInput.Text = c.SshCommand;
        ConfirmCheck.IsChecked = c.RequiresConfirmation;
        HeadersPanel.Children.Clear();
        _headers.Clear();
        foreach (var h in c.Headers) AddHeaderRow(h);
        UpdateKind();
        _loading = false;
    }

    private void New(QuickCommandKind kind)
    {
        var c = new CustomQuickCommand
        {
            Name = kind == QuickCommandKind.Ssh ? L.T("New SSH command") : L.T("New HTTP request"),
            Kind = kind,
            Path = "/",
            SshCommand = "",
            RequiresConfirmation = kind == QuickCommandKind.Ssh,
        };
        _commands.Add(c);
        RefreshList();
        Select(c);
        NameInput.Focus();
        NameInput.SelectAll();
    }

    private void UpdateKind()
    {
        var ssh = SshChip.IsChecked == true;
        HttpPanel.Visibility = ssh ? Visibility.Collapsed : Visibility.Visible;
        SshPanel.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnKindChanged(object sender, RoutedEventArgs e)
    {
        if (HttpPanel is null) return;
        UpdateKind();
    }

    private void OnCommandSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CommandList.SelectedItem is not CustomQuickCommand c || ReferenceEquals(c, _current)) return;
        if (_current is not null && !Collect(_current, out _)) { CommandList.SelectedItem = _current; return; }
        Select(c);
    }

    private void AddHeaderRow(QuickHeader? h)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6), FlowDirection = FlowDirection.LeftToRight };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new TextBox { Text = h?.Name ?? "", Tag = "Authorization", FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont") };
        name.SetResourceReference(StyleProperty, "HintBox");
        var plain = new TextBox { Text = h is { IsSecret: false } ? h.Value : "", FontFamily = name.FontFamily };
        var secret = new PasswordBox { ToolTip = h is { IsSecret: true } ? L.T("Saved (encrypted). Type to replace it.") : null };
        var isSecret = new CheckBox { Content = L.T("Secret"), IsChecked = h?.IsSecret == true, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var remove = new Button { Width = 30, Height = 30, Margin = new Thickness(6, 0, 0, 0), ToolTip = L.T("Remove header") };
        remove.SetResourceReference(StyleProperty, "SubtleButton");
        var x = new System.Windows.Shapes.Path { Width = 10, Height = 10 };
        x.SetResourceReference(StyleProperty, "VectorIcon");
        x.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "GeoClose");
        remove.Content = x;
        Grid.SetColumn(plain, 2);
        Grid.SetColumn(secret, 2);
        Grid.SetColumn(isSecret, 3);
        Grid.SetColumn(remove, 4);
        foreach (UIElement el in new UIElement[] { name, plain, secret, isSecret, remove }) grid.Children.Add(el);
        var row = new HeaderRow { Root = grid, Name = name, Plain = plain, Secret = secret, IsSecret = isSecret, SavedProtected = h is { IsSecret: true } ? h.ProtectedValue : "" };
        void Sync()
        {
            var s = isSecret.IsChecked == true;
            plain.Visibility = s ? Visibility.Collapsed : Visibility.Visible;
            secret.Visibility = s ? Visibility.Visible : Visibility.Collapsed;
        }
        isSecret.Checked += (_, _) => { if (plain.Text.Length > 0) { secret.Password = plain.Text; plain.Text = ""; } Sync(); };
        isSecret.Unchecked += (_, _) => Sync();
        remove.Click += (_, _) => { HeadersPanel.Children.Remove(grid); _headers.Remove(row); };
        Sync();
        _headers.Add(row);
        HeadersPanel.Children.Add(grid);
    }

    private void OnAddHeaderClick(object sender, RoutedEventArgs e) => AddHeaderRow(null);

    /// <summary>Copies the form into <paramref name="c"/>; false (with the reason shown) when it is not valid.</summary>
    private bool Collect(CustomQuickCommand c, out string? error)
    {
        error = null;
        var name = NameInput.Text.Trim();
        if (name.Length == 0) error = L.T("Give the command a name.");
        var kind = SshChip.IsChecked == true ? QuickCommandKind.Ssh : QuickCommandKind.Http;
        var headers = new List<QuickHeader>();
        foreach (var r in _headers)
        {
            var hn = r.Name.Text.Trim();
            if (hn.Length == 0) continue;
            var h = new QuickHeader { Name = hn };
            if (r.IsSecret.IsChecked == true)
            {
                if (r.Secret.Password.Length > 0) h.SetValue(r.Secret.Password, secret: true);
                else { h.IsSecret = true; h.ProtectedValue = r.SavedProtected; }
            }
            else h.SetValue(r.Plain.Text, secret: false);
            headers.Add(h);
        }
        var probe = new CustomQuickCommand
        {
            Id = c.Id, Name = name, Kind = kind, Method = MethodCombo.SelectedItem as string ?? "GET", Path = PathInput.Text.Trim(), Headers = headers,
            Body = BodyInput.Text, ContentType = ContentTypeInput.Text.Trim(), SshCommand = SshCommandInput.Text.Trim(), RequiresConfirmation = ConfirmCheck.IsChecked == true,
        };
        if (error is null && kind == QuickCommandKind.Http)
        {
            try
            {
                var req = QuickRequests.Custom(probe);
                if (_profile is not null && Uri.TryCreate(_profile.Url, UriKind.Absolute, out var b)) req.ResolveUrl(b);
            }
            catch (QuickCommandException ex) { error = ex.Message; }
        }
        if (error is null && kind == QuickCommandKind.Ssh && probe.SshCommand.Length == 0) error = L.T("Type the command to run over SSH.");
        if (error is not null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return false;
        }
        ErrorText.Visibility = Visibility.Collapsed;
        c.Name = probe.Name; c.Kind = probe.Kind; c.Method = probe.Method; c.Path = probe.Path.Length == 0 ? "/" : probe.Path; c.Headers = probe.Headers;
        c.Body = probe.Body; c.ContentType = probe.ContentType.Length == 0 ? "application/json" : probe.ContentType; c.SshCommand = probe.SshCommand;
        c.RequiresConfirmation = probe.RequiresConfirmation;
        return true;
    }

    private bool SaveAll()
    {
        if (_profile is null) return false;
        if (_current is not null && !Collect(_current, out _)) return false;
        _profile.QuickCommands = [.. _commands.Select(c => c.Clone())];
        _profile.SshUser = SshUserInput.Text;
        _profile.SshPort = int.TryParse(SshPortInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 22;
        _profile.SshKeyPath = SshKeyInput.Text;
        if (SshPasswordInput.Password.Length > 0) _profile.SetSshPassword(SshPasswordInput.Password);
        SshPasswordInput.Password = "";
        _save?.Invoke();
        RefreshList();
        if (_current is not null) CommandList.SelectedItem = _current;
        return true;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => SaveAll();

    private void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (!SaveAll() || _current is null || _profile is null) return;
        var saved = _profile.QuickCommands.FirstOrDefault(c => c.Id == _current.Id);
        if (saved is not null) RunRequested?.Invoke(saved);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        _commands.Remove(_current);
        _current = null;
        RefreshList();
        Select(_commands.FirstOrDefault());
        if (_profile is not null)
        {
            _profile.QuickCommands = [.. _commands.Select(c => c.Clone())];
            _save?.Invoke();
        }
    }

    private void OnNewHttpClick(object sender, RoutedEventArgs e)
    {
        if (_current is not null && !Collect(_current, out _)) return;
        New(QuickCommandKind.Http);
    }

    private void OnNewSshClick(object sender, RoutedEventArgs e)
    {
        if (_current is not null && !Collect(_current, out _)) return;
        New(QuickCommandKind.Ssh);
    }

    private void OnBrowseKeyClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Choose a private key file"),
            InitialDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
            Filter = L.T("All files") + "|*.*",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) SshKeyInput.Text = dlg.FileName;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Closed?.Invoke();

    /// <summary>Screenshot runs: show a command without touching the profile's saved copy.</summary>
    public void ShowDemo(NetworkDeviceProfile profile, string selectId) => Open(profile, () => { }, selectId);
}
