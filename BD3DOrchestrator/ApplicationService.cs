using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Hosting;

namespace BD3DOrchestrator;

internal sealed class ApplicationService(Func<App> appFactory, IHostApplicationLifetime lifetime) : IHostedService
{
    private App? _app;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Thread thread = new(this.StartApp);
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void StartApp()
    {
        try
        {
            this._app = appFactory();
            this._app.Exit += (_, _) => lifetime.StopApplication();
            this._app.InitializeComponent();
            this._app.Run();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.GetBaseException().Message, "BD3D Orchestrator: cannot start", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            lifetime.StopApplication();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (this._app is { Dispatcher: { HasShutdownStarted: false } dispatcher } app)
        {
            try
            {
                await dispatcher.InvokeAsync(app.Shutdown, DispatcherPriority.Normal, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
