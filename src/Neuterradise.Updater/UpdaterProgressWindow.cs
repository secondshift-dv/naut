using System.Runtime.InteropServices;

namespace Neuterradise.Updater;

/// <summary>Native, non-authoritative progress presentation for the isolated helper.</summary>
internal sealed class UpdaterProgressWindow : IDisposable
{
    private readonly object _gate = new();
    private readonly Thread _thread;
    private ReplacementProgress _latest = new(ReplacementPhase.ValidatingHandoff, 0, 0);
    private bool _finished;

    public static UpdaterProgressWindow? TryCreate()
    {
        try { return new UpdaterProgressWindow(); }
        catch (Exception) { return null; }
    }

    private UpdaterProgressWindow()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Naut update progress" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Report(ReplacementProgress progress)
    {
        lock (_gate)
        {
            _latest = progress;
            Monitor.Pulse(_gate);
        }
    }

    private void Run()
    {
        IProgressDialog? dialog = null;
        var started = false;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("F8383852-FCD3-11D1-A6B9-006097DF5BD4"), throwOnError: true)!;
            dialog = (IProgressDialog)Activator.CreateInstance(type)!;
            dialog.SetTitle("Naut ? Application update");
            // Marquee, no estimate and no Cancel: replacement owns its recovery lifecycle.
            dialog.StartProgressDialog(IntPtr.Zero, IntPtr.Zero, 0x20 | 0x04 | 0x40, IntPtr.Zero);
            started = true;
            ReplacementProgress? displayed = null;
            while (true)
            {
                ReplacementProgress current;
                lock (_gate)
                {
                    if (_finished) break;
                    current = _latest;
                    if (current == displayed)
                    {
                        Monitor.Wait(_gate, TimeSpan.FromMilliseconds(250));
                        continue;
                    }
                }
                dialog.SetLine(1, Describe(current.Phase), false, IntPtr.Zero);
                dialog.SetLine(2, current.Phase == ReplacementPhase.Copying
                    ? $"{current.CompletedFiles:N0} / {current.TotalFiles:N0} files copied"
                    : "Naut will reopen automatically after successful replacement.", false, IntPtr.Zero);
                dialog.SetLine(3, "Keep this computer powered on.", false, IntPtr.Zero);
                displayed = current;
            }
        }
        catch (Exception)
        {
            // Shell/UI failure must never change the filesystem or recovery outcome.
        }
        finally
        {
            if (dialog is not null)
            {
                try { if (started) dialog.StopProgressDialog(); }
                catch (Exception) { }
                try { Marshal.FinalReleaseComObject(dialog); }
                catch (Exception) { }
            }
        }
    }

    private static string Describe(ReplacementPhase phase) => phase switch
    {
        ReplacementPhase.ValidatingHandoff => "Checking update approval?",
        ReplacementPhase.WaitingForParent => "Waiting for Naut to close?",
        ReplacementPhase.Copying => "Preparing the new installation?",
        ReplacementPhase.VerifyingStaging => "Verifying the new installation files?",
        ReplacementPhase.RecordingBackup => "Recording the original installation backup?",
        ReplacementPhase.VerifyingBackup => "Verifying the rollback backup?",
        ReplacementPhase.Installing => "Replacing application files?",
        ReplacementPhase.VerifyingInstallation => "Checking installed application files?",
        ReplacementPhase.Restarting => "Reopening Naut?",
        ReplacementPhase.Completed => "Application replacement completed.",
        _ => "Updating Naut?"
    };

    public void Dispose()
    {
        lock (_gate)
        {
            _finished = true;
            Monitor.PulseAll(_gate);
        }
        // A malfunctioning shell must not delay the updater or retain its operation lease.
        _thread.Join(TimeSpan.FromMilliseconds(500));
    }

    [ComImport, Guid("EBBC7C04-315E-11D2-B62F-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProgressDialog
    {
        void StartProgressDialog(IntPtr parent, IntPtr enableModeless, uint flags, IntPtr reserved);
        void StopProgressDialog();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetAnimation(IntPtr instance, uint resourceId);
        [PreserveSig]
        [return: MarshalAs(UnmanagedType.Bool)]
        bool HasUserCancelled();
        void SetProgress(uint completed, uint total);
        void SetProgress64(ulong completed, ulong total);
        void SetLine(uint line, [MarshalAs(UnmanagedType.LPWStr)] string text,
            [MarshalAs(UnmanagedType.Bool)] bool compactPath, IntPtr reserved);
        void SetCancelMsg([MarshalAs(UnmanagedType.LPWStr)] string message, IntPtr reserved);
        void Timer(uint action, IntPtr reserved);
    }
}
