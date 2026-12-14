using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace W1sleyEdition;

public enum NotificationKind
{
    Success,
    Info,
    Warning,
    Error
}

public sealed class AppNotificationRecord : INotifyPropertyChanged
{
    private static readonly System.Windows.Media.Brush SuccessBrush = Freeze("#3FD08F");
    private static readonly System.Windows.Media.Brush InfoBrush = Freeze("#4DD0E1");
    private static readonly System.Windows.Media.Brush WarningBrush = Freeze("#F3B05A");
    private static readonly System.Windows.Media.Brush ErrorBrush = Freeze("#EE5D75");
    private bool _isRead;

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public NotificationKind Kind { get; set; }
    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (_isRead == value) return;
            _isRead = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRead)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonIgnore]
    public string TimeLabel
    {
        get
        {
            var local = Timestamp.ToLocalTime();
            if (local.Date == DateTime.Today) return $"Bugün {local:HH:mm}";
            if (local.Date == DateTime.Today.AddDays(-1)) return $"Dün {local:HH:mm}";
            return local.ToString("dd.MM.yyyy HH:mm");
        }
    }

    [JsonIgnore]
    public System.Windows.Media.Brush AccentBrush => Kind switch
    {
        NotificationKind.Success => SuccessBrush,
        NotificationKind.Warning => WarningBrush,
        NotificationKind.Error => ErrorBrush,
        _ => InfoBrush
    };

    private static System.Windows.Media.Brush Freeze(string color)
    {
        var brush = (System.Windows.Media.SolidColorBrush)new System.Windows.Media.BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class NotificationHistoryService
{
    private const int MaxEntries = 60;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public List<AppNotificationRecord> Load()
    {
        try
        {
            if (!File.Exists(AppPaths.NotificationHistoryPath)) return [];
            var records = JsonSerializer.Deserialize<List<AppNotificationRecord>>(
                File.ReadAllText(AppPaths.NotificationHistoryPath), JsonOptions) ?? [];
            return records.OrderByDescending(item => item.Timestamp).Take(MaxEntries).ToList();
        }
        catch
        {
            return [];
        }
    }

    public void Save(IEnumerable<AppNotificationRecord> records)
    {
        AppPaths.EnsureCreated();
        var path = AppPaths.NotificationHistoryPath;
        var temporaryPath = path + ".tmp";
        var snapshot = records.OrderByDescending(item => item.Timestamp).Take(MaxEntries).ToList();
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(snapshot, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }
}
