using ZapretPro.Core.Infrastructure;

namespace ZapretPro.Core.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "OdnaKnopkaTests", Guid.NewGuid().ToString("N"));
    private string PathOf => Path.Combine(_dir, "settings.json");

    public SettingsStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Broken_settings_file_is_replaced_by_backup_and_not_reset_to_defaults()
    {
        var store = new SettingsStore(PathOf);
        store.Update(s => s.TelegramSecret = "secret-1");
        store.Update(s => s.LastStrategyId = "ALT9"); // теперь в .bak — версия с секретом

        File.WriteAllText(PathOf, "{ обрыв посреди записи");

        Assert.Equal("secret-1", store.Load().TelegramSecret);
        store.Update(s => s.GameMode = true);

        var after = store.Load();
        Assert.Equal("secret-1", after.TelegramSecret);
        Assert.True(after.GameMode);
    }

    [Fact]
    public void Locked_settings_file_is_not_overwritten_with_defaults()
    {
        var store = new SettingsStore(PathOf);
        store.Update(s => s.TelegramSecret = "secret-1");
        File.Delete(PathOf + ".bak");

        using (new FileStream(PathOf, FileMode.Open, FileAccess.Read, FileShare.None))
            store.Update(s => s.GameMode = true); // файл занят — изменение теряется, но не настройки

        Assert.Equal("secret-1", store.Load().TelegramSecret);
    }
}
