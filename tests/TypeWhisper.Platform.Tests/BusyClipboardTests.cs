using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.Platform.Tests;

/// <summary>Uses the real clipboard of Windows while another thread keeps it open, as a remote desktop session does.</summary>
public sealed class BusyClipboardTests
{
    private const string Previous = "what the user copied before", Dictated = "the dictated text";

    [Fact]
    public Task TextIsStillWrittenOnceTheOtherAppIsDone() => OnClipboardAsync(async clipboard =>
    {
        await clipboard.SetPersistentTextAsync(Previous, CancellationToken.None);
        using var holder = Holder.Open(TimeSpan.FromMilliseconds(500));

        using var lease = await clipboard.BeginTemporaryTextAsync(Dictated, CancellationToken.None);

        Assert.True(holder.Released);
        Assert.Equal(Dictated, await ReadAsync(clipboard));
        Assert.Equal(ClipboardRestoreResult.Restored, await clipboard.RestoreAsync(lease, CancellationToken.None));
        Assert.Equal(Previous, await ReadAsync(clipboard));
    });

    [Fact]
    public Task PreviousContentComesBackOnceTheOtherAppIsDone() => OnClipboardAsync(async clipboard =>
    {
        await clipboard.SetPersistentTextAsync(Previous, CancellationToken.None);
        using var lease = await clipboard.BeginTemporaryTextAsync(Dictated, CancellationToken.None);
        using var holder = Holder.Open(TimeSpan.FromMilliseconds(1500));

        Assert.Equal(ClipboardRestoreResult.Restored, await clipboard.RestoreAsync(lease, CancellationToken.None));
        Assert.Equal(Previous, await ReadAsync(clipboard));
    });

    [Fact]
    public Task SomethingTheOtherAppCopiedMeanwhileStays() => OnClipboardAsync(async clipboard =>
    {
        await clipboard.SetPersistentTextAsync(Previous, CancellationToken.None);
        using var lease = await clipboard.BeginTemporaryTextAsync(Dictated, CancellationToken.None);
        using var holder = Holder.Open(TimeSpan.FromMilliseconds(60), empties: true);

        Assert.Equal(ClipboardRestoreResult.ClipboardChanged, await clipboard.RestoreAsync(lease, CancellationToken.None));
        Assert.Null(await ReadAsync(clipboard));
    });

    [Fact]
    public Task AClipboardThatStaysBusyIsGivenUpAndLeftAlone() => OnClipboardAsync(async clipboard =>
    {
        await clipboard.SetPersistentTextAsync(Previous, CancellationToken.None);
        using (Holder.Open(TimeSpan.FromSeconds(30)))
        {
            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<ExternalException>(() => clipboard.BeginTemporaryTextAsync(Dictated, CancellationToken.None));
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }
        Assert.Equal(Previous, await ReadAsync(clipboard));
    });

    private static async Task<string?> ReadAsync(WindowsClipboardTransaction clipboard) => (await clipboard.ReadTextStateAsync(CancellationToken.None)).Text;

    // The clipboard belongs to a window, and its operations stay on the thread of that window, as in the app.
    private static async Task OnClipboardAsync(Func<WindowsClipboardTransaction, Task> test)
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows locks its clipboard.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new WindowContext();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
            context.Post(async _ =>
            {
                try
                {
                    using var clipboard = new WindowsClipboardTransaction(window);
                    await test(clipboard);
                    done.SetResult();
                }
                catch (Exception ex) { done.SetException(ex); }
                finally { context.End(); }
            }, null);
            context.Run();
            DestroyWindow(window);
        }) { IsBackground = true };
        // Clearing the clipboard sends a message to the window that filled it. A waiting STA thread still answers it.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class WindowContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        internal void Run() { foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state); }
        internal void End() => _queue.CompleteAdding();
    }

    private sealed class Holder : IDisposable
    {
        private readonly ManualResetEventSlim _open = new(), _end = new();
        private readonly Thread _thread;
        private bool _opened;
        internal volatile bool Released;

        private Holder(TimeSpan time, bool empties)
        {
            _thread = new Thread(() =>
            {
                for (var attempt = 0; attempt < 100 && !(_opened = NativeMethods.OpenClipboard(IntPtr.Zero)); attempt++) Thread.Sleep(10);
                if (_opened && empties) NativeMethods.EmptyClipboard();
                _open.Set();
                _end.Wait(time);
                Released = true;
                if (_opened) NativeMethods.CloseClipboard();
            }) { IsBackground = true };
        }

        internal static Holder Open(TimeSpan time, bool empties = false)
        {
            var holder = new Holder(time, empties);
            holder._thread.Start();
            holder._open.Wait();
            Assert.True(holder._opened);
            return holder;
        }

        public void Dispose() { _end.Set(); _thread.Join(); }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint extended, string type, string name, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
}
