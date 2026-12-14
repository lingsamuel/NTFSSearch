using NtfsSearch.Core;
using Xunit;

namespace NtfsSearch.Tests;

public sealed class DesktopSettingsTests
{
    [Fact]
    public void DiscoveringMoreCommandsKeepsHiddenItemsAndPublishedPreferences()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var initial = new DesktopSettings(SkipExitIndexSave: true).WithExplorerCommands(new()
            {
                ["verb:vscode"] = new("通过 Code 打开", true),
                ["title:Code (Auto)"] = new("Code (Auto)", true)
            });
            var hidden = initial.WithExplorerCommands(new() { ["verb:vscode"] = new("通过 Code 打开", false) });
            var discovered = hidden.WithExplorerCommands(new() { ["verb:git_shell"] = new("Git Bash Here", true) });
            discovered.Save(directory);

            Assert.True(initial.ExplorerCommands!["verb:vscode"].Enabled);
            Assert.Equal(2, hidden.ExplorerCommands!.Count);
            var restored = DesktopSettings.Load(directory);
            Assert.True(restored.SkipExitIndexSave);
            Assert.False(restored.ExplorerCommands!["verb:vscode"].Enabled);
            Assert.True(restored.ExplorerCommands["title:Code (Auto)"].Enabled);
            Assert.Equal("Git Bash Here", restored.ExplorerCommands["verb:git_shell"].Label);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void InvalidGrowthValuesKeepDisabledOptionsAndOtherLimits()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var saved = new DesktopSettings(Language: "en")
            {
                Growth = new(Enabled: false, Archive: false, Days: 0, LimitMiB: 42, SampleMinutes: -1, WriteMinutes: 90)
            };
            saved.Save(directory);
            var defaults = new GrowthSettings();
            var restored = DesktopSettings.Load(directory);
            Assert.Equal(saved with
            {
                Growth = saved.Growth with { Days = defaults.Days, SampleMinutes = defaults.SampleMinutes }
            }, restored);
            Assert.False(saved.Growth.Valid);
            Assert.True(restored.Growth.Valid);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void LegacySettingsEnableFolderSizesAndExplicitDisablePersists()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{"SkipExitIndexSave":true}""");
            var legacy = DesktopSettings.Load(directory);
            Assert.True(legacy.SearchDirectorySizes);
            (legacy with { SearchDirectorySizes = false }).Save(directory);
            var saved = DesktopSettings.Load(directory);
            Assert.False(saved.SearchDirectorySizes);
            Assert.True(saved.SkipExitIndexSave);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void FileMenuPreferencesDefaultToEnabledAndPersistIndependently()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{"Language":"en"}""");
            var settings = DesktopSettings.Load(directory);
            Assert.True(settings.ShowDefaultApp);
            Assert.True(settings.ShowExplorerCommands);
            Assert.True(settings.ShowMenuIcons);
            foreach (bool name in new[] { true, false })
            foreach (bool commands in new[] { true, false })
            foreach (bool icons in new[] { true, false })
            {
                var next = settings with { ShowDefaultApp = name, ShowExplorerCommands = commands, ShowMenuIcons = icons };
                next.Save(directory);
                Assert.Equal(next, DesktopSettings.Load(directory));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void LegacySettingsUseIndexDefaultsAndRoundTripEachPreference()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{"SearchDirectorySizes":false}""");
            var legacy = DesktopSettings.Load(directory);
            Assert.True(legacy.PrecomputeSort);
            Assert.False(legacy.IndexCreationTime);
            Assert.True(legacy.IndexModifiedTime);
            Assert.True(legacy.IndexFileSize);

            DesktopSettings[] updates =
            [
                legacy with { PrecomputeSort = false },
                legacy with { IndexCreationTime = true },
                legacy with { IndexModifiedTime = false },
                legacy with { IndexFileSize = false }
            ];
            foreach (var update in updates)
            {
                update.Save(directory);
                Assert.Equal(update, DesktopSettings.Load(directory));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ExitSavePreferenceSurvivesRestartAlongsideTheExistingSnapshot()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            Assert.False(DesktopSettings.Load(directory).SkipExitIndexSave);
            Assert.False(Directory.Exists(directory));
            Directory.CreateDirectory(directory);
            string snapshot = Path.Combine(directory, ExitSnapshotStore.FileName);
            byte[] existing = [2, 4, 6, 8];
            File.WriteAllBytes(snapshot, existing);

            new DesktopSettings(SkipExitIndexSave: true).Save(directory);
            Assert.True(DesktopSettings.Load(directory).SkipExitIndexSave);
            Assert.Equal(existing, File.ReadAllBytes(snapshot));

            new DesktopSettings().Save(directory);
            Assert.False(DesktopSettings.Load(directory).SkipExitIndexSave);
            Assert.Equal(existing, File.ReadAllBytes(snapshot));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
