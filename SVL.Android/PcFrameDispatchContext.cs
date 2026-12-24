using System.Runtime.ExceptionServices;
using global::Android.OS;

namespace SVL.Android;

// View.PostDelayed(Action) creates a new Java peer on each schedule.
internal sealed class PcUiTick(Action refresh) : Java.Lang.Object, Java.Lang.IRunnable
{
    public void Run() => refresh();
}

// Only for MonoGame's single worker calling Send sequentially. Never install
// this as the system SynchronizationContext or change the EGL owner thread.
internal sealed class PcFrameDispatchContext(Looper main) : SynchronizationContext, IDisposable
{
    private readonly Handler _handler = new(main);
    private readonly FrameRequest _request = new();

    public override void Send(SendOrPostCallback callback, object? state)
    {
        if (main.IsCurrentThread)
        {
            callback(state);
            return;
        }

        _request.Callback = callback;
        _request.State = state;
        _request.Failure = null;
        if (!_handler.Post(_request))
            throw new InvalidOperationException("Android 主线程已停止接收游戏帧。");
        _request.Done.WaitOne();
        _request.Failure?.Throw();
    }

    public void Dispose()
    {
        _request.Done.Dispose();
        _request.Dispose();
        _handler.Dispose();
    }

    private sealed class FrameRequest : Java.Lang.Object, Java.Lang.IRunnable
    {
        internal readonly AutoResetEvent Done = new(false);
        internal SendOrPostCallback? Callback;
        internal object? State;
        internal ExceptionDispatchInfo? Failure;

        public void Run()
        {
            try { Callback!(State); }
            catch (Exception ex) { Failure = ExceptionDispatchInfo.Capture(ex); }
            finally
            {
                Callback = null;
                State = null;
                Done.Set();
            }
        }
    }
}
