using System.Threading;
using System.Threading.Tasks;

namespace BD3DOrchestrator.Tests.Fakes;

internal sealed class FakeJobRunner : IJobRunner
{
    public HardwareCapabilities Capabilities { get; set; } = HardwareCapabilities.None;

    public async Task<HardwareCapabilities> ProbeCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        this.Capabilities;

    public async Task LoadAsync(Job job, string path, CancellationToken cancellationToken = default)
    {
    }

    public async Task LoadStealFileAsync(Job job, string path, CancellationToken cancellationToken = default)
    {
    }

    public async Task<bool> RunAsync(Job job, CancellationToken cancellationToken = default) => true;

    public void CleanupStaleTempDirectories()
    {
    }
}
