using Connector.Desktop.Models;
using Connector.Desktop.Services;
using Xunit;

namespace Connector.Desktop.Tests;

public sealed class AtomicSettingsSaveTests
{
    [Theory]
    [InlineData("not-base64")]
    [InlineData("AQIDBA==")]
    public void InvalidSavedCredentialReturnsNoValue(string ciphertext)
    {
        Assert.False(SettingsService.TryDecryptToken(ciphertext, out var value));
        Assert.Empty(value);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("")]
    public void UnreadableJsonIsPreservedAndDoesNotPreventStartup(string original)
    {
        var directory = Directory.CreateTempSubdirectory("connector-settings-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(path, original);
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.NotEmpty(settings.DeviceId);
            Assert.Empty(settings.TokenCipherBase64);
            Assert.False(File.Exists(path));
            var recovered = Assert.Single(Directory.GetFiles(directory.FullName, "*.invalid"));
            Assert.Equal(recovered, service.RecoveredSettingsPath);
            Assert.Equal(original, File.ReadAllText(recovered));

            service.Save(new AppSettings { DeviceId = "saved-after-recovery" });
            Assert.Equal("saved-after-recovery", service.Load().DeviceId);
            Assert.Null(service.RecoveredSettingsPath);
            Assert.Equal(original, File.ReadAllText(recovered));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FailedReplacementPreservesCompletePreviouslySavedSettings()
    {
        var path = Path.Combine(Path.GetTempPath(), "connector-save-" + Guid.NewGuid().ToString("N"), "settings.json");
        var service = new SettingsService(path);
        service.Save(new AppSettings { DeviceId = "preserved-device", TeklaStandardLocalPath = @"C:\Company\Preserved", TokenCipherBase64 = "fixture-cipher" });
        var original = File.ReadAllBytes(path);
        using var competingReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var failure = Record.Exception(() => service.Save(new AppSettings { DeviceId = "replacement" }));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString() ?? "Replacement unexpectedly succeeded.");
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal("preserved-device", service.Load().DeviceId);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }
}
