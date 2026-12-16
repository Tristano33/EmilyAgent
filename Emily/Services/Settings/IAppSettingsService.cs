using Emily.Models;

namespace Emily.Services.Settings;

public interface IAppSettingsService
{
    string BaseDirectory { get; }
    string SettingsFilePath { get; }
    AppSettings Load();
    void Save(AppSettings settings);
}
