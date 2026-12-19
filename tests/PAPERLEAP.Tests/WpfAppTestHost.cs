using System.Windows;
using System.Windows.Threading;

namespace PAPERLEAP.Tests;

/// <summary>
/// Hosts a single shared WPF Application on a dedicated background STA thread so multiple
/// UI test classes can instantiate MainWindow and UserControls within the same test AppDomain.
/// </summary>
internal static class WpfAppTestHost
{
    private static readonly Lazy<Dispatcher> AppDispatcher = new(StartHost, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task RunAsync(Func<Task> action)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var dispatcher = AppDispatcher.Value;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await dispatcher.InvokeAsync(async () =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                try
                {
                    await action();
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static Dispatcher StartHost()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var app = new App();
                app.InitializeComponent();
                // App.xaml sets OnMainWindowClose. Closing the first test window must
                // not tear down the shared application while later UI tests are running.
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                ready.TrySetResult(dispatcher);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "PAPERLEAP-WpfTestHost"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }
}
