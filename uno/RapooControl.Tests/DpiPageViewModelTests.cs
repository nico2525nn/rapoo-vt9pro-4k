using RapooControl.Device;
using RapooControl.ViewModels;

namespace RapooControl.Tests;

[TestFixture]
public sealed class DpiPageViewModelTests
{
    [Test]
    public async Task EditingAStage_MarksDirtyAndApplies()
    {
        var dir = Directory.CreateTempSubdirectory("rapoo-test").FullName;
        using var service = new DeviceService(dir, new VirtualMouse());
        var shell = new MainViewModel(service);
        Snapshot? snapshot = null;
        for (var i = 0; i < 100 && snapshot is null; i++)
        {
            await Task.Delay(20);
            snapshot = service.Cached;
        }
        shell.Dpi.Load(snapshot!);
        Assert.Multiple(() =>
        {
            Assert.That(shell.Dpi.StageCount, Is.EqualTo(7));
            Assert.That(shell.Dpi.IsDirty, Is.False);
            Assert.That(shell.Dpi.PollingRateOptions, Does.Contain("4,000 Hz"));
        });

        shell.Dpi.Stages[0].X = 912;
        shell.Dpi.StageCountIndex = 2;
        Assert.That(shell.Dpi.IsDirty, Is.True);
        await shell.Dpi.ApplyAsync();

        Assert.Multiple(() =>
        {
            Assert.That(shell.Dpi.IsDirty, Is.False);
            Assert.That(service.Cached!.Dpi.Stages[0].X, Is.EqualTo(900));
            Assert.That(service.Cached.Dpi.StageCount, Is.EqualTo(3));
            Assert.That(shell.Dpi.Stages[4].IsVisible, Is.False);
        });
        Directory.Delete(dir, recursive: true);
    }
}
