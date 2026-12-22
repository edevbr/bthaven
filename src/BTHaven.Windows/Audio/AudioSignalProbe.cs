using System.Diagnostics;
using System.Runtime.InteropServices;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.Windows.Audio;

// OpenAsync=Success says nothing about audibility. This logs how long the default render endpoint
// stays silent after an open, which is the gap the user hears as "connected but no sound".
// It meters the whole endpoint mix, so another app playing at the same time also counts as signal.
public static class AudioSignalProbe
{
    // About -60 dBFS: above the dithering floor, below any real programme material.
    internal const float SignalThreshold = 0.001f;
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    internal readonly record struct PeakMeter(Func<float> Read, Action Release);

    // One dedicated MTA thread owns the meter: Core Audio interfaces have no cross-apartment proxy.
    public static Task RunAsync(IWindowsDiagnosticLogger logger, string? deviceId, CancellationToken cancellationToken)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Run(logger, deviceId, OpenDefaultRenderMeter, Interval, Window, cancellationToken);
            }
            finally
            {
                finished.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "BTHaven.AudioSignalProbe",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return finished.Task;
    }

    // Synchronous so no continuation leaves the probe's thread. Never throws: a metering failure
    // must not touch the audio path.
    internal static void Run(
        IWindowsDiagnosticLogger logger,
        string? deviceId,
        Func<PeakMeter> openMeter,
        TimeSpan interval,
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        PeakMeter? meter = null;
        var readOnce = false;
        Exception? lastFailure = null;
        try
        {
            while (true)
            {
                var elapsed = Stopwatch.GetElapsedTime(startedAt);
                try
                {
                    meter ??= openMeter();
                    var peak = meter.Value.Read();
                    readOnce = true;
                    if (peak > SignalThreshold)
                    {
                        logger.Info("A2DP.Audio.FirstSignal", new Dictionary<string, object?>
                        {
                            ["deviceId"] = deviceId,
                            ["msSinceOpened"] = (long)elapsed.TotalMilliseconds,
                            ["scope"] = "defaultRenderEndpoint",
                        });
                        return;
                    }
                }
                catch (Exception exception)
                {
                    // The endpoint can be invalidated while A2DP opens; reopen on the next tick.
                    lastFailure = exception;
                    meter?.Release();
                    meter = null;
                }

                if (elapsed >= window)
                {
                    if (!readOnce && lastFailure is not null)
                    {
                        LogFailure(logger, deviceId, lastFailure);
                        return;
                    }

                    logger.Info("A2DP.Audio.NoSignal", new Dictionary<string, object?>
                    {
                        ["deviceId"] = deviceId,
                        ["windowMs"] = (long)window.TotalMilliseconds,
                        ["scope"] = "defaultRenderEndpoint",
                    });
                    return;
                }

                if (cancellationToken.WaitHandle.WaitOne(interval))
                {
                    if (!readOnce && lastFailure is not null)
                    {
                        LogFailure(logger, deviceId, lastFailure);
                    }

                    return;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // The token source went away: same as cancelled. An exception on this thread kills the app.
        }
        finally
        {
            meter?.Release();
        }
    }

    private static void LogFailure(IWindowsDiagnosticLogger logger, string? deviceId, Exception exception) =>
        logger.Warning("A2DP.Audio.ProbeFailed", new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId,
            ["error"] = exception.GetType().Name,
            ["hresult"] = exception.HResult,
            ["step"] = exception.Data["step"] as string ?? "read",
        });

    // Raw vtable calls instead of [ComImport] casts: once CsWinRT registers its global ComWrappers
    // (any WinRT use, so always in the app), casting a ComImport object throws InvalidCastException.
    private static PeakMeter OpenDefaultRenderMeter()
    {
        var step = "enumerator";
        IntPtr enumerator = 0, endpoint = 0, meter = 0;
        try
        {
            var clsid = MMDeviceEnumeratorClsid;
            var enumeratorIid = IMMDeviceEnumeratorIid;
            Check(CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxAll, ref enumeratorIid, out enumerator));
            step = "defaultEndpoint";
            Check(Slot<GetDefaultAudioEndpointFn>(enumerator, 4)(enumerator, DataFlowRender, RoleMultimedia, out endpoint));
            step = "activate";
            var meterIid = IAudioMeterInformationIid;
            Check(Slot<ActivateFn>(endpoint, 3)(endpoint, ref meterIid, ClsctxAll, IntPtr.Zero, out meter));
            var getPeak = Slot<GetPeakValueFn>(meter, 3);
            var owned = meter;
            meter = 0;
            return new PeakMeter(
                () =>
                {
                    Check(getPeak(owned, out var peak));
                    return peak;
                },
                () => Marshal.Release(owned));
        }
        catch (Exception exception)
        {
            exception.Data["step"] = step;
            throw;
        }
        finally
        {
            Release(meter);
            Release(endpoint);
            Release(enumerator);
        }
    }

    private static void Check(int hresult) => Marshal.ThrowExceptionForHR(hresult);

    private static void Release(IntPtr instance)
    {
        if (instance != 0)
        {
            Marshal.Release(instance);
        }
    }

    // Slots count IUnknown's QueryInterface/AddRef/Release as 0-2.
    private static T Slot<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private const int DataFlowRender = 0;
    private const int RoleMultimedia = 1;
    private const int ClsctxAll = 0x17;
    private static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IMMDeviceEnumeratorIid = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IAudioMeterInformationIid = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr instance);

    // IMMDeviceEnumerator slot 4 (after EnumAudioEndpoints).
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDefaultAudioEndpointFn(IntPtr self, int dataFlow, int role, out IntPtr endpoint);

    // IMMDevice slot 3.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ActivateFn(IntPtr self, ref Guid iid, int context, IntPtr activationParams, out IntPtr instance);

    // IAudioMeterInformation slot 3.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPeakValueFn(IntPtr self, out float peak);
}
