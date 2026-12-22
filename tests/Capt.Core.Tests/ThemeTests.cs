using Capt.Core;

namespace Capt.Core.Tests;

public sealed class ThemeTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Theme\":987,\"OpenRouterModel\":\"custom\"}")]
    public void MissingOrUnknownThemeUsesWindowsAndRoundTrips(string json)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "settings.json");
            File.WriteAllText(path, json);
            var store = new JsonSettingsStore(path);
            Assert.Equal(AppTheme.System, store.Current.Theme);
            Assert.Equal(json, File.ReadAllText(path));
            var id = store.Current.ActiveProfileId;
            foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light, AppTheme.System })
            {
                Assert.True(store.TrySaveTheme(theme));
                store = new JsonSettingsStore(path);
                Assert.Equal(theme, store.Current.Theme);
                Assert.Equal(id, store.Current.ActiveProfileId);
                if (json.Contains("custom")) Assert.Equal("custom", store.Current.OpenRouterModel);
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void FailedSaveRestoresPreviousTheme()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "settings.json");
            var store = new JsonSettingsStore(path);
            Assert.True(store.TrySaveTheme(AppTheme.Dark));
            Directory.CreateDirectory(path + ".tmp");
            Assert.False(store.TrySaveTheme(AppTheme.Light));
            Assert.Equal(AppTheme.Dark, store.Current.Theme);
            Assert.Equal(AppTheme.Dark, new JsonSettingsStore(path).Current.Theme);
        }
        finally { folder.Delete(true); }
    }
}
