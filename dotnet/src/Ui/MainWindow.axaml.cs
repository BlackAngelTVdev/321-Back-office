using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BackOffice.Io;
using BackOffice.Model;
using BackOffice.Mqtt;

namespace BackOffice.Ui;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _statusTimer = new();
    private readonly DispatcherTimer _clockTimer = new();
    private readonly List<ProductRow> _productRows = new();
    private readonly List<(DayOfWeek Day, TextBox Open, TextBox Close)> _hoursFields = new();

    private static readonly IBrush OpenBrush = new SolidColorBrush(Color.Parse("#7BD88F"));
    private static readonly IBrush ClosedBrush = new SolidColorBrush(Color.Parse("#E08585"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#8B95A5"));
    private static readonly IBrush OpenBadgeBrush = new SolidColorBrush(Color.Parse("#16281C"));
    private static readonly IBrush ClosedBadgeBrush = new SolidColorBrush(Color.Parse("#2A1A1A"));

    private BusinessProfile _business = new();
    private string _filePath = string.Empty;
    private string _baseDir = Directory.GetCurrentDirectory();
    private List<string> _warnings = new();
    private Bitmap? _logoBitmap;
    private Bitmap? _specialBitmap;
    private bool _suppressSpecialChange;
    private bool _suppressHoursChange;
    private string? _pendingFile;
    private MqttTimeSubscriber? _timeSubscriber;
    private long? _mqttUnixTime;
    private DateTime _mqttReceivedUtc;
    private bool? _openState;
    private string? _coopRegisteredId;
    private DateTime _coopStatusSentUtc;
    private volatile CoopDirectory _directory = CoopDirectory.Empty;
    private string? _lastRejection;
    private DateTime _lastRejectionUtc;

    public MainWindow()
        : this(null)
    {
    }

    public MainWindow(string? initialFile)
    {
        _pendingFile = initialFile;

        // Annuaire mémorisé : permet de vérifier les messages reçus même si la
        // coopérative est injoignable au démarrage.
        _directory = CoopDirectory.Load(DataDirectory());

        InitializeComponent();
        WireEvents();
        BuildHoursEditor();

        _statusTimer.Tick += OnStatusTimerTick;
        _clockTimer.Tick += OnClockTick;
        RefreshTimeLabel();
        ScheduleClockTick();

        var publishConfig = MqttPublisher.ConfigFromEnvironment();
        PublishButton.IsEnabled = !string.IsNullOrWhiteSpace(publishConfig?.Topic);
        ToolTip.SetTip(
            PublishButton,
            "Publie le business sur le broker et le topic définis dans .env (BACKOFFICE_MQTT_TOPIC).");

        RefreshHeader();
        RefreshProducts();
        RefreshSpecialCombo();
        RefreshHoursEditor();
    }

    /// <summary>Fichier affiché au démarrage : « DJ Dam's » (heure lue dans data/time.json).</summary>
    public static string DefaultDataFile()
        => DataFile("business.json");

    /// <summary>Fichier des données personnelles (bouton « Mes données »).</summary>
    public static string OwnDataFile()
        => DataFile("business.json");

    /// <summary>Chemin d'un fichier de data/ (surchargé par BACKOFFICE_DATA_FILE).</summary>
    private static string DataFile(string fileName)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("BACKOFFICE_DATA_FILE");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var found = FindDataFile(start, fileName);
            if (found is not null)
            {
                return found;
            }
        }

        return Path.Combine(AppContext.BaseDirectory, "data", fileName);
    }

    private static string DataDirectory()
    {
        try
        {
            return BusinessStore.DirectoryOf(DefaultDataFile());
        }
        catch (Exception)
        {
            return Directory.GetCurrentDirectory();
        }
    }

    private static string? FindDataFile(string startDirectory, string fileName)
    {
        var directory = new DirectoryInfo(startDirectory);

        for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "data", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        StartTimeSubscription();

        var file = _pendingFile;
        _pendingFile = null;

        if (await OpenBusinessAsync(string.IsNullOrWhiteSpace(file) ? DefaultDataFile() : file))
        {
            StartCoopRegistration();
        }
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await SaveCurrentAsync();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _clockTimer.Stop();
        _timeSubscriber?.Dispose();
        _logoBitmap?.Dispose();
        _specialBitmap?.Dispose();
        DisposeRows();
        base.OnClosed(e);
    }

    private void WireEvents()
    {
        OpenButton.Click += async (_, _) => await OpenFileDialogAsync();
        MineButton.Click += async (_, _) => await OpenBusinessAsync(OwnDataFile());
        SaveButton.Click += async (_, _) => await SaveCurrentAsync();
        ExportButton.Click += async (_, _) => await ExportSingleFileAsync();
        PublishButton.Click += async (_, _) => await PublishCurrentAsync();

        BrowseLogoButton.Click += async (_, _) => await BrowseLogoAsync();
        BrowsePictureButton.Click += async (_, _) => await BrowsePictureAsync();

        NameBox.LostFocus += (_, _) => ApplyNameEdit();
        IdBox.LostFocus += (_, _) => ApplyIdEdit();
        LogoBox.LostFocus += (_, _) => ApplyLogoEdit();
        SpecialCombo.SelectionChanged += (_, _) => ApplySpecial();

        ProductList.SelectionChanged += (_, _) => SelectProduct(ProductList.SelectedIndex);

        AddButton.Click += async (_, _) => await AddProductAsync();
        UpdateButton.Click += async (_, _) => await UpdateProductAsync();
        RemoveButton.Click += async (_, _) => await RemoveProductAsync();
    }

    // ---------- Affichage ----------

    private void ApplyBusinessToUi()
    {
        IdBox.Text = _business.Id;
        NameBox.Text = _business.Name;
        LogoBox.Text = _business.Logo;
        _openState = null;
        RefreshTimeLabel();

        RefreshSpecialCombo();
        RefreshProducts();
        RefreshHeader();
        RefreshHoursEditor();
        UpdateWindowTitle();
    }

    private void RefreshHeader()
    {
        SetBitmap(LogoImage, _business.Logo, 480, 270, ref _logoBitmap);

        NameLabel.Text = string.IsNullOrWhiteSpace(_business.Name) ? "(sans nom)" : _business.Name;
        IdLabel.Text = string.IsNullOrWhiteSpace(_business.Id) ? "(sans ID)" : _business.Id;

        var special = _business.FindProduct(_business.SpecialProductId);
        if (special is not null)
        {
            SetBitmap(SpecialImage, special.Picture, 88, 88, ref _specialBitmap);
            SpecialName.Text = $"{special.Name}\n{special.Id}";
            SpecialPrice.Text = Validation.FormatPrice(special.PriceCents);
        }
        else
        {
            SetBitmap(SpecialImage, null, 88, 88, ref _specialBitmap);
            SpecialName.Text = "Aucun produit phare";
            SpecialPrice.Text = "—";
        }
    }

    private void SetBitmap(Image target, string? reference, int width, int height, ref Bitmap? slot)
    {
        var next = ImageLoader.Load(reference, _baseDir) ?? ImageLoader.Placeholder(width, height);
        target.Source = next;
        slot?.Dispose();
        slot = next;
    }

    private void RefreshProducts(int selectRow = -1)
    {
        ProductList.ItemsSource = null;
        DisposeRows();

        foreach (var product in _business.Products)
        {
            var icon = ImageLoader.Load(product.Picture, _baseDir) ?? ImageLoader.Placeholder(48, 48);
            _productRows.Add(new ProductRow(
                icon,
                $"{product.Id} — {product.Name} — {Validation.FormatPrice(product.PriceCents)}"));
        }

        ProductList.ItemsSource = _productRows;

        if (selectRow >= 0 && selectRow < _productRows.Count)
        {
            ProductList.SelectedIndex = selectRow;
        }
    }

    private void DisposeRows()
    {
        foreach (var row in _productRows)
        {
            row.Icon?.Dispose();
        }

        _productRows.Clear();
    }

    private void RefreshSpecialCombo()
    {
        _suppressSpecialChange = true;
        try
        {
            var labels = _business.Products
                .Select(product => $"{product.Id} — {product.Name}")
                .ToList();

            SpecialCombo.ItemsSource = labels;
            SpecialCombo.SelectedIndex = _business.IndexOfProduct(_business.SpecialProductId);
        }
        finally
        {
            _suppressSpecialChange = false;
        }
    }

    // ---------- Édition de la fiche ----------

    private void ApplyNameEdit()
    {
        var name = (NameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            NameBox.Text = _business.Name;
            _ = Dialogs.ShowWarningAsync(this, "Nom manquant", "Le nom du commerce ne peut pas être vide.");
            return;
        }

        _business.Name = name;
        RefreshHeader();
        UpdateWindowTitle();
    }

    private void ApplyIdEdit()
    {
        var id = (IdBox.Text ?? string.Empty).Trim();
        if (id == _business.Id)
        {
            return;
        }

        if (!Validation.IsValidBusinessId(id))
        {
            IdBox.Text = _business.Id;
            _ = Dialogs.ShowWarningAsync(
                this,
                "ID invalide",
                "L'ID doit respecter le format COM-XXXX (COM- suivi de 4 chiffres).");
            return;
        }

        _business.Id = id;
        RefreshHeader();
        UpdateWindowTitle();
    }

    private void ApplyLogoEdit()
    {
        _business.Logo = (LogoBox.Text ?? string.Empty).Trim();
        RefreshHeader();
    }

    /// <summary>
    /// Heure reçue par MQTT (prioritaire, avance avec le temps écoulé depuis le message),
    /// sinon time.json, sinon heure du PC.
    /// </summary>
    private void RefreshTimeLabel()
    {
        var unixTimeStamp = CurrentUnixTime();
        var fromMqtt = _mqttUnixTime is not null;

        TimeLabel.Text = fromMqtt
            ? $"Heure : {Validation.FormatUnixTime(unixTimeStamp)} (MQTT)"
            : $"Heure : {Validation.FormatUnixTime(unixTimeStamp)}";
        TimeStampLabel.Text = $"UnixTimeStamp : {unixTimeStamp}";

        RefreshOpenStatus(unixTimeStamp);
    }

    /// <summary>Heure de référence : dernier timestamp MQTT (qui avance), sinon time.json, sinon PC.</summary>
    private long CurrentUnixTime()
    {
        if (_mqttUnixTime is long received)
        {
            var elapsed = (long)(DateTime.UtcNow - _mqttReceivedUtc).TotalSeconds;
            return received + Math.Max(elapsed, 0);
        }

        return TimeStore.Resolve(_filePath);
    }

    /// <summary>Badge « Ouvert / Fermé » calculé sur l'heure affichée, donc sur le timestamp.</summary>
    private void RefreshOpenStatus(long unixTimeStamp)
    {
        var moment = DateTimeOffset.FromUnixTimeSeconds(unixTimeStamp).ToLocalTime();
        var hours = _business.HoursFor(moment.DayOfWeek);
        var isOpen = OpeningHours.IsOpen(_business, moment);

        if (isOpen)
        {
            OpenStatusLabel.Text = hours is not null
                && Validation.TryParseTimeOfDay(hours.Close, out var closing)
                ? $"Ouvert jusqu'à {Validation.FormatTimeOfDay(closing)}"
                : "Ouvert";
            OpenStatusLabel.Foreground = OpenBrush;
            OpenStatusBadge.Background = OpenBadgeBrush;
        }
        else if (hours is not null
            && Validation.TryParseTimeOfDay(hours.Open, out var opening)
            && moment.TimeOfDay < opening)
        {
            OpenStatusLabel.Text = $"Fermé — ouvre à {Validation.FormatTimeOfDay(opening)}";
            OpenStatusLabel.Foreground = ClosedBrush;
            OpenStatusBadge.Background = ClosedBadgeBrush;
        }
        else
        {
            OpenStatusLabel.Text = hours is not null && !hours.IsClosed ? "Fermé" : "Fermé aujourd'hui";
            OpenStatusLabel.Foreground = ClosedBrush;
            OpenStatusBadge.Background = ClosedBadgeBrush;
        }

        TrackOpenState(isOpen);
    }

    /// <summary>
    /// Publie un log MQTT sur le topic d'archivage quand la boutique passe de fermée
    /// à ouverte (ou l'inverse). Le premier état observé sert de référence et n'est
    /// pas publié : seules les transitions le sont.
    /// </summary>
    private void TrackOpenState(bool isOpen)
    {
        var previous = _openState;
        _openState = isOpen;

        if (previous is null || previous == isOpen)
        {
            return;
        }

        PublishTransition(isOpen);
    }

    /// <summary>
    /// Bascule ouverte / fermée : le log et le <c>setStatus</c> partent dans la même
    /// tâche, avec le même horodatage. L'état annoncé est celui calculé par les
    /// horaires, celui-là même qui affiche le badge et qui déclenche /logs.
    /// </summary>
    private void PublishTransition(bool isOpen)
    {
        var logConfig = MqttLogPublisher.ConfigFromEnvironment();
        var coopConfig = MqttCoopClient.ConfigFromEnvironment();
        var business = _business;
        var baseDir = _baseDir;

        var sendLog = logConfig is not null
            && !string.IsNullOrWhiteSpace(logConfig.Topic);
        var sendStatus = coopConfig is not null
            && !string.IsNullOrWhiteSpace(coopConfig.Topic)
            && _coopRegisteredId == business.Id;

        if (!sendLog && !sendStatus)
        {
            return;
        }

        var from = Validation.IsValidBusinessId(business.Id) ? business.Id : "321-backoffice";
        var text = isOpen ? "DJ Dam's est ouverte" : "DJ Dam's est fermée";
        var timestamp = DateTime.UtcNow;

        _coopStatusSentUtc = timestamp;

        _ = Task.Run(() =>
        {
            string? error = null;

            if (sendLog)
            {
                MqttLogPublisher.Publish(logConfig!, from, text, baseDir, timestamp, out error);
            }

            if (sendStatus)
            {
                error ??= SendCoopStatus(coopConfig!, business, baseDir, isOpen, timestamp);
            }

            if (error is not null)
            {
                Dispatcher.UIThread.Post(() => ShowStatus($"MQTT : {error}", 6000));
            }
        });
    }

    /// <summary>
    /// <c>setStatus</c> ; si SERV-Coop ne connaît plus la BP (service redémarré),
    /// on la réenregistre puis on réannonce l'état. Renvoie le motif d'erreur éventuel.
    /// </summary>
    private static string? SendCoopStatus(
        MqttConfig config,
        BusinessProfile business,
        string baseDir,
        bool isOpen,
        DateTime timestamp)
    {
        MqttCoopClient.SetStatus(config, business.Id, isOpen, baseDir, timestamp, out var error);

        if (error is not null && error.Contains("inconnue", StringComparison.OrdinalIgnoreCase))
        {
            MqttCoopClient.Register(config, business, baseDir, out var registerError, out _);
            if (registerError is null)
            {
                MqttCoopClient.SetStatus(config, business.Id, isOpen, baseDir, timestamp, out error);
            }
        }

        return error;
    }

    /// <summary>Sept lignes « jour / ouverture / fermeture » dans la fiche du commerce.</summary>
    private void BuildHoursEditor()
    {
        _hoursFields.Clear();
        HoursGrid.Children.Clear();
        HoursGrid.RowDefinitions.Clear();

        for (var row = 0; row < OpeningHours.WeekOrder.Length; row++)
        {
            var day = OpeningHours.WeekOrder[row];
            HoursGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var label = new TextBlock
            {
                Text = OpeningHours.ShortDayName(day),
                Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var open = new TextBox { Watermark = "06:30", FontSize = 12 };
            var dash = new TextBlock
            {
                Text = "–",
                Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var close = new TextBox { Watermark = "19:00", FontSize = 12 };

            open.LostFocus += (_, _) => ApplyHoursEdit();
            close.LostFocus += (_, _) => ApplyHoursEdit();

            Grid.SetRow(label, row);
            Grid.SetColumn(label, 0);
            Grid.SetRow(open, row);
            Grid.SetColumn(open, 1);
            Grid.SetRow(dash, row);
            Grid.SetColumn(dash, 2);
            Grid.SetRow(close, row);
            Grid.SetColumn(close, 3);

            HoursGrid.Children.Add(label);
            HoursGrid.Children.Add(open);
            HoursGrid.Children.Add(dash);
            HoursGrid.Children.Add(close);

            _hoursFields.Add((day, open, close));
        }
    }

    private void RefreshHoursEditor()
    {
        _suppressHoursChange = true;
        try
        {
            foreach (var field in _hoursFields)
            {
                var hours = _business.HoursFor(field.Day);
                field.Open.Text = hours?.Open ?? string.Empty;
                field.Close.Text = hours?.Close ?? string.Empty;
            }
        }
        finally
        {
            _suppressHoursChange = false;
        }
    }

    /// <summary>Lit les sept lignes ; vide des deux côtés = fermé, format invalide = retour arrière.</summary>
    private void ApplyHoursEdit()
    {
        if (_suppressHoursChange)
        {
            return;
        }

        var next = new List<OpeningHours>();
        foreach (var field in _hoursFields)
        {
            var openText = (field.Open.Text ?? string.Empty).Trim();
            var closeText = (field.Close.Text ?? string.Empty).Trim();

            if (openText.Length == 0 && closeText.Length == 0)
            {
                next.Add(new OpeningHours { Day = field.Day });
                continue;
            }

            if (!Validation.TryParseTimeOfDay(openText, out var open)
                || !Validation.TryParseTimeOfDay(closeText, out var close))
            {
                RefreshHoursEditor();
                _ = Dialogs.ShowWarningAsync(
                    this,
                    "Horaire invalide",
                    $"{OpeningHours.DayName(field.Day)} : indiquez deux heures au format HH:mm "
                    + "(ou laissez vide pour fermer ce jour).");
                return;
            }

            next.Add(new OpeningHours
            {
                Day = field.Day,
                Open = Validation.FormatTimeOfDay(open),
                Close = Validation.FormatTimeOfDay(close),
            });
        }

        _business.Hours.Clear();
        _business.Hours.AddRange(next);

        RefreshHoursEditor();
        RefreshOpenStatus(CurrentUnixTime());
        ShowStatus("Horaires mis à jour.", 3000);
    }

    /// <summary>Abonnement au topic d'heure (BACKOFFICE_MQTT_TIME_TOPIC) : chaque message met l'horloge à jour.</summary>
    private void StartTimeSubscription()
    {
        var config = MqttTimeSubscriber.ConfigFromEnvironment();
        if (config is null || string.IsNullOrWhiteSpace(config.Topic))
        {
            return;
        }

        _timeSubscriber = new MqttTimeSubscriber(config, OnMqttTime, OnMqttStatus, AcceptIncoming);
        _timeSubscriber.Start();
    }

    /// <summary>
    /// N'accepte un message que si son émetteur figure dans l'annuaire de la
    /// coopérative et que la signature de l'enveloppe est valide (contrat v2).
    /// </summary>
    private bool AcceptIncoming(string json)
    {
        if (Envelope.TryVerify(json, _directory.PublicKeyOf, out _, out var reason))
        {
            return true;
        }

        ReportRejected(reason);
        return false;
    }

    /// <summary>Un seul message par motif et par 30 s : un flux refusé ne noie pas la barre d'état.</summary>
    private void ReportRejected(string reason)
    {
        var message = $"MQTT : message ignoré — {reason}.";
        if (message == _lastRejection && DateTime.UtcNow - _lastRejectionUtc < TimeSpan.FromSeconds(30))
        {
            return;
        }

        _lastRejection = message;
        _lastRejectionUtc = DateTime.UtcNow;
        Dispatcher.UIThread.Post(() => ShowStatus(message, 8000));
    }

    private void OnMqttTime(long unixTimeStamp)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _mqttUnixTime = unixTimeStamp;
            _mqttReceivedUtc = DateTime.UtcNow;
            RefreshTimeLabel();
            ScheduleClockTick();
            ShowStatus(
                $"Heure MQTT reçue : {Validation.FormatUnixTime(unixTimeStamp)} ({unixTimeStamp})", 3000);
        });
    }

    private void OnMqttStatus(string message)
        => Dispatcher.UIThread.Post(() => ShowStatus(message, 6000));

    /// <summary>
    /// Enregistre la BP au démarrage auprès de SERV-Coop : commande <c>register</c> dans
    /// une enveloppe UMDD (type <c>command</c>) contenant la BP et sa spécialité.
    /// </summary>
    private void StartCoopRegistration()
    {
        var config = MqttCoopClient.ConfigFromEnvironment();
        if (config is null || string.IsNullOrWhiteSpace(config.Topic))
        {
            return;
        }

        var business = _business;
        var baseDir = _baseDir;
        var isOpen = _openState ?? false;

        _coopRegisteredId = business.Id;
        _coopStatusSentUtc = DateTime.UtcNow;

        _ = Task.Run(() =>
        {
            // Annuaire complet : sans lui, aucune signature reçue ne peut être vérifiée.
            var directoryNote = string.Empty;
            if (MqttCoopClient.FetchDirectory(
                    config, business.Id, baseDir, out var directory, out var directoryError)
                && directory is not null)
            {
                _directory = directory;
                directory.Save(baseDir, out var saveError);
                directoryNote = $"annuaire {directory.Count} clés"
                    + (saveError is null ? string.Empty : $" ({saveError})");
            }
            else if (!string.IsNullOrWhiteSpace(directoryError))
            {
                directoryNote = $"annuaire indisponible ({directoryError})";
            }

            MqttCoopClient.Register(config, business, baseDir, out var error, out var warning);

            if (error is null)
            {
                // register ne change pas l'état : setStatus l'annonce à la coopérative.
                MqttCoopClient.SetStatus(config, business.Id, isOpen, baseDir, out error);
            }

            var notes = new List<string>();
            if (warning is not null)
            {
                notes.Add(warning);
            }

            if (directoryNote.Length > 0)
            {
                notes.Add(directoryNote);
            }

            var note = notes.Count == 0 ? string.Empty : $" ({string.Join(" · ", notes)})";
            var message = error is null
                ? $"SERV-Coop : {business.Id} enregistré{note} sur {config.Topic}."
                : $"SERV-Coop : {error}{note}";

            Dispatcher.UIThread.Post(() => ShowStatus(message, 8000));
        });
    }

    /// <summary>Annonce l'état ouvert / fermé de la BP à SERV-Coop (commande setStatus).</summary>
    private void PublishCoopStatus(bool isOpen)
    {
        var config = MqttCoopClient.ConfigFromEnvironment();
        if (config is null || string.IsNullOrWhiteSpace(config.Topic))
        {
            return;
        }

        var business = _business;
        var baseDir = _baseDir;

        // Seule une BP déjà enregistrée peut annoncer son état.
        if (_coopRegisteredId != business.Id)
        {
            return;
        }

        var timestamp = DateTime.UtcNow;
        _coopStatusSentUtc = timestamp;

        _ = Task.Run(() =>
        {
            var error = SendCoopStatus(config, business, baseDir, isOpen, timestamp);
            if (error is not null)
            {
                Dispatcher.UIThread.Post(() => ShowStatus($"SERV-Coop : {error}", 6000));
            }
        });
    }

    /// <summary>Programme le prochain rafraîchissement sur la seconde pleine suivante.</summary>
    private void ScheduleClockTick()
    {
        var now = DateTime.Now;
        var nextSecond = new DateTime(
            now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second).AddSeconds(1);

        _clockTimer.Interval = nextSecond - now + TimeSpan.FromMilliseconds(20);
        _clockTimer.Start();
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        _clockTimer.Stop();
        RefreshTimeLabel();
        ScheduleClockTick();

        // Réémet l'état toutes les ~55 s : une bascule manquée (app suspendue) ou un
        // redémarrage de SERV-Coop laisserait sinon la coopérative sur un état faux.
        if (_openState is bool isOpen
            && DateTime.UtcNow - _coopStatusSentUtc >= TimeSpan.FromSeconds(55))
        {
            PublishCoopStatus(isOpen);
        }
    }

    private void ApplySpecial()
    {
        if (_suppressSpecialChange)
        {
            return;
        }

        var index = SpecialCombo.SelectedIndex;
        if (index < 0 || index >= _business.Products.Count)
        {
            return;
        }

        _business.SpecialProductId = _business.Products[index].Id;
        RefreshHeader();
    }

    private void SelectProduct(int index)
    {
        if (index < 0 || index >= _business.Products.Count)
        {
            return;
        }

        var product = _business.Products[index];
        ProductIdBox.Text = product.Id;
        ProductNameBox.Text = product.Name;
        ProductPictureBox.Text = product.Picture;
        PriceBox.Value = product.PriceCents / 100m;
    }

    // ---------- Édition des produits ----------

    private Product ReadProductForm() => new()
    {
        Id = (ProductIdBox.Text ?? string.Empty).Trim(),
        Name = (ProductNameBox.Text ?? string.Empty).Trim(),
        Picture = (ProductPictureBox.Text ?? string.Empty).Trim(),
        PriceCents = ReadPriceCents(),
    };

    private int ReadPriceCents()
        => (int)Math.Round((PriceBox.Value ?? 0m) * 100m, MidpointRounding.AwayFromZero);

    private async Task AddProductAsync()
    {
        var product = ReadProductForm();

        if (!Validation.IsValidProductId(product.Id))
        {
            await Dialogs.ShowWarningAsync(this, "ID invalide", "L'ID produit doit respecter le format PROD-XXXX.");
            return;
        }

        if (product.Name.Length == 0)
        {
            await Dialogs.ShowWarningAsync(this, "Nom manquant", "Le nom du produit ne peut pas être vide.");
            return;
        }

        if (_business.IndexOfProduct(product.Id) >= 0)
        {
            await Dialogs.ShowWarningAsync(this, "ID en double", $"Un produit utilise déjà l'ID {product.Id}.");
            return;
        }

        _business.Products.Add(product);
        if (_business.SpecialProductId.Length == 0)
        {
            _business.SpecialProductId = product.Id;
        }

        RefreshSpecialCombo();
        RefreshProducts(_business.Products.Count - 1);
        RefreshHeader();
        ShowStatus($"Produit {product.Id} ajouté.");
    }

    private async Task UpdateProductAsync()
    {
        var row = ProductList.SelectedIndex;
        if (row < 0 || row >= _business.Products.Count)
        {
            return;
        }

        var updated = ReadProductForm();

        if (!Validation.IsValidProductId(updated.Id))
        {
            await Dialogs.ShowWarningAsync(this, "ID invalide", "L'ID produit doit respecter le format PROD-XXXX.");
            return;
        }

        if (updated.Name.Length == 0)
        {
            await Dialogs.ShowWarningAsync(this, "Nom manquant", "Le nom du produit ne peut pas être vide.");
            return;
        }

        var existing = _business.IndexOfProduct(updated.Id);
        if (existing >= 0 && existing != row)
        {
            await Dialogs.ShowWarningAsync(
                this, "ID en double", $"Un autre produit utilise déjà l'ID {updated.Id}.");
            return;
        }

        var previousId = _business.Products[row].Id;
        _business.Products[row] = updated;

        if (_business.SpecialProductId == previousId)
        {
            _business.SpecialProductId = updated.Id;
        }

        RefreshSpecialCombo();
        RefreshProducts(row);
        RefreshHeader();
        ShowStatus($"Produit {updated.Id} mis à jour.");
    }

    private async Task RemoveProductAsync()
    {
        var row = ProductList.SelectedIndex;
        if (row < 0 || row >= _business.Products.Count)
        {
            return;
        }

        var removedId = _business.Products[row].Id;
        if (!await Dialogs.ConfirmAsync(this, "Supprimer le produit", $"Supprimer {removedId} ?"))
        {
            return;
        }

        _business.Products.RemoveAt(row);
        if (_business.SpecialProductId == removedId)
        {
            _business.SpecialProductId = _business.Products.Count == 0 ? string.Empty : _business.Products[0].Id;
        }

        RefreshSpecialCombo();
        RefreshProducts(Math.Min(row, _business.Products.Count - 1));
        RefreshHeader();
    }

    // ---------- Fichiers ----------

    private async Task OpenFileDialogAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Ouvrir un business (JSON)",
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetFolderAsync(_baseDir),
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Business") { Patterns = new[] { "*.json" } },
                new FilePickerFileType("Tous les fichiers") { Patterns = new[] { "*" } },
            },
        });

        if (files.Count > 0)
        {
            await OpenBusinessAsync(files[0].Path.LocalPath);
        }
    }

    public async Task<bool> OpenBusinessAsync(string filePath)
    {
        var result = BusinessStore.Load(filePath);
        if (!result.Ok)
        {
            await Dialogs.ShowErrorAsync(this, "Fichier invalide", string.Join('\n', result.Errors));
            ShowStatus($"Échec du chargement : {filePath}", 6000);
            return false;
        }

        _business = result.Business;
        _filePath = filePath;
        _baseDir = BusinessStore.DirectoryOf(filePath);
        _warnings = new List<string>(result.Warnings);

        var cachedDirectory = CoopDirectory.Load(_baseDir);
        if (!cachedDirectory.IsEmpty)
        {
            _directory = cachedDirectory;
        }

        if (_mqttUnixTime is null && TimeStore.Read(_filePath) is null)
        {
            _warnings.Add($"Heure introuvable ou invalide ({TimeStore.FileName}) : heure du PC affichée.");
        }

        ApplyBusinessToUi();

        ShowStatus(
            _warnings.Count == 0
                ? $"Chargé : {filePath}"
                : $"Chargé : {filePath} — {string.Join(" · ", _warnings)}",
            _warnings.Count == 0 ? 6000 : 10000);

        return true;
    }

    private async Task SaveCurrentAsync()
    {
        if (_filePath.Length == 0)
        {
            await ExportSingleFileAsync();
            return;
        }

        // Comme l'export : images embarquées en base64, fichier autonome.
        await SaveToAsync(_filePath, embedImages: true);
    }

    private async Task ExportSingleFileAsync()
    {
        var suggested = _business.Id.Length == 0
            ? "business-export.json"
            : $"business-{_business.Id}.json";

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Exporter le business (images incluses)",
            SuggestedFileName = suggested,
            DefaultExtension = "json",
            SuggestedStartLocation = await TryGetFolderAsync(_baseDir),
            FileTypeChoices = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } } },
        });

        if (file is null)
        {
            return;
        }

        await SaveToAsync(file.Path.LocalPath, embedImages: true);
    }

    private async Task<bool> SaveToAsync(string path, bool embedImages)
    {
        var problems = ValidateBusiness();
        if (problems.Count > 0)
        {
            await Dialogs.ShowWarningAsync(this, "Données incomplètes", string.Join('\n', problems));
            return false;
        }

        if (!BusinessStore.Save(path, _business, embedImages, out var error))
        {
            await Dialogs.ShowErrorAsync(this, "Échec de l'enregistrement", error ?? "Erreur inconnue.");
            return false;
        }

        _filePath = path;
        _baseDir = BusinessStore.DirectoryOf(path);
        UpdateWindowTitle();
        ShowStatus($"Enregistré : {path}", 6000);

        // register est idempotent : renvoyer la BP met à jour ses données à la coopérative.
        StartCoopRegistration();
        return true;
    }

    private async Task PublishCurrentAsync()
    {
        var config = MqttPublisher.ConfigFromEnvironment();
        if (config is null || string.IsNullOrWhiteSpace(config.Topic))
        {
            await Dialogs.ShowWarningAsync(
                this,
                "MQTT non configuré",
                "Définissez le broker et BACKOFFICE_MQTT_TOPIC dans le fichier .env.");
            return;
        }

        var payload = BusinessStore.Serialize(_business, _baseDir, embedImages: false, indented: false);

        if (!MqttPublisher.Publish(config, payload, out var error))
        {
            await Dialogs.ShowErrorAsync(this, "Échec de la publication MQTT", error ?? "Erreur inconnue.");
            return;
        }

        ShowStatus($"Publié sur {config.Topic}", 6000);
    }

    // ---------- Assistants ----------

    private async Task BrowseLogoAsync()
    {
        var file = await PickImageAsync("Choisir un logo 16:9");
        if (file is null)
        {
            return;
        }

        var reference = RelativeImagePath(file);
        LogoBox.Text = reference;
        _business.Logo = reference;
        RefreshHeader();
    }

    private async Task BrowsePictureAsync()
    {
        var file = await PickImageAsync("Choisir une image produit");
        if (file is not null)
        {
            ProductPictureBox.Text = RelativeImagePath(file);
        }
    }

    private async Task<string?> PickImageAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetFolderAsync(_baseDir),
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Images")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
                },
            },
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    private async Task<IStorageFolder?> TryGetFolderAsync(string path)
    {
        try
        {
            var uri = new Uri(Path.GetFullPath(path) + Path.DirectorySeparatorChar);
            return await StorageProvider.TryGetFolderFromPathAsync(uri);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private List<string> ValidateBusiness()
    {
        var problems = new List<string>();

        if (!Validation.IsValidBusinessId(_business.Id))
        {
            problems.Add("ID du commerce invalide (format attendu COM-XXXX).");
        }

        if (string.IsNullOrWhiteSpace(_business.Name))
        {
            problems.Add("Le nom du commerce est vide.");
        }

        if (_business.Products.Count == 0)
        {
            problems.Add("Le business doit contenir au moins un produit.");
        }

        foreach (var product in _business.Products)
        {
            if (!Validation.IsValidProductId(product.Id))
            {
                problems.Add($"Produit {product.Name} : ID invalide (format attendu PROD-XXXX).");
            }

            if (string.IsNullOrWhiteSpace(product.Name))
            {
                problems.Add($"Produit {product.Id} : nom vide.");
            }

            if (product.PriceCents < 0)
            {
                problems.Add($"Produit {product.Id} : prix négatif.");
            }
        }

        if (_business.IndexOfProduct(_business.SpecialProductId) < 0)
        {
            problems.Add("Le produit phare doit référencer un produit existant.");
        }

        foreach (var hours in _business.Hours)
        {
            if (!hours.IsClosed
                && (!Validation.TryParseTimeOfDay(hours.Open, out _)
                    || !Validation.TryParseTimeOfDay(hours.Close, out _)))
            {
                problems.Add($"Horaires de {OpeningHours.DayName(hours.Day)} invalides (format HH:mm).");
            }
        }

        return problems;
    }

    private string RelativeImagePath(string absolutePath)
    {
        var relative = Path.GetRelativePath(_baseDir, absolutePath);
        return relative.StartsWith("..", StringComparison.Ordinal)
            ? absolutePath
            : relative.Replace('\\', '/');
    }

    private void UpdateWindowTitle()
    {
        var suffix = _business.Name.Length == 0
            ? string.Empty
            : $" — {_business.Name} ({_business.Id})";

        Title = "321 Back Office" + suffix;
    }

    private void ShowStatus(string message, int milliseconds = 4000)
    {
        StatusLabel.Text = message;
        _statusTimer.Stop();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(milliseconds, 500));
        _statusTimer.Start();
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        _statusTimer.Stop();
        StatusLabel.Text = string.Empty;
    }
}
