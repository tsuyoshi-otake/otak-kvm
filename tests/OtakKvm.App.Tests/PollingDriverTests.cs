using System.Windows.Threading;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Tests;

/// <summary>Page polling rests while the window is minimized (#81).</summary>
public sealed class PollingDriverTests
{
    [Fact]
    public void Ticks_StopWhileMinimized_AndGoOnAfterwards()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var minimized = true;
                var asked = 0;
                var ticks = 0;
                var driver = new PollingDriver(
                    TimeSpan.FromMilliseconds(10),
                    () =>
                    {
                        ticks++;
                        return Task.CompletedTask;
                    },
                    () =>
                    {
                        asked++;
                        return minimized;
                    });

                driver.Start();
                ticks.ShouldBe(1);          // the first paint has data whatever the window does
                PumpUntil(() => asked >= 5);
                ticks.ShouldBe(1);

                minimized = false;
                PumpUntil(() => ticks >= 3);
                driver.Stop();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        failure.ShouldBeNull();
    }

    private static void PumpUntil(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(1);
        }
    }
}
