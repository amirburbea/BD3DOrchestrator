using System.Threading;
using System.Threading.Tasks;

namespace BD3DOrchestrator;

public interface IJobRunner
{
    Task LoadAsync(Job job, string path, CancellationToken cancellationToken = default);
    Task LoadStealFileAsync(Job job, string path, CancellationToken cancellationToken = default);
    Task<bool> RunAsync(Job job, CancellationToken cancellationToken = default);
    void CleanupStaleTempDirectories();
}
