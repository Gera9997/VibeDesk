using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using VibeDesk.Infrastructure;

namespace VibeDesk;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\VibeDesk_SingleInstance_Mutex";
    private const string ActivateEventName = "Local\\VibeDesk_Activate_Event";

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;

    public App()
    {
        // Перехватываем необработанные исключения в UI-потоке
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Перехватываем необработанные исключения в фоновых потоках
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
    }

    private static void WaitForParentProcessExitIfRequested(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arg.Substring("--wait-pid=".Length), out int pid) &&
                pid > 0 && pid != Environment.ProcessId)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    proc.WaitForExit(6000);
                }
                catch { }
                break;
            }
        }
    }

    public void ReleaseInstanceLockForRestart()
    {
        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;

        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            try { _instanceMutex.Dispose(); } catch { }
            _instanceMutex = null;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try { SetCurrentProcessExplicitAppUserModelID(AppPaths.AppUserModelId); } catch { }
        try { AppPaths.EnsureDirectories(); } catch { }

        bool waitPidRequested = e.Args.Any(a => a.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase));
        if (waitPidRequested)
        {
            WaitForParentProcessExitIfRequested(e.Args);
        }

        bool createdNew = false;
        int maxAttempts = waitPidRequested ? 8 : 1;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
            if (createdNew) break;

            if (attempt + 1 < maxAttempts)
            {
                try { _instanceMutex.Dispose(); } catch { }
                _instanceMutex = null;
                Thread.Sleep(250);
            }
        }

        if (!createdNew)
        {
            // Another VibeDesk instance is already running — ask it to restore its window and exit cleanly (code 0).
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
            }
            catch { }
            try { _instanceMutex?.Dispose(); } catch { }
            _instanceMutex = null;
            Shutdown(0);
            Environment.Exit(0);
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        bool startMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/minimized", StringComparison.OrdinalIgnoreCase));

        var mainWindow = new MainWindow(startMinimized);
        MainWindow = mainWindow;

        if (startMinimized)
        {
            // Create HWND so Loaded / signaling / host startup run normally while staying hidden in tray
            mainWindow.ShowInTaskbar = false;
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Show();
            mainWindow.Hide();
            mainWindow.WindowState = WindowState.Normal;
            mainWindow.ShowInTaskbar = true;
        }
        else
        {
            mainWindow.Show();
        }

        var listenerThread = new Thread(() =>
        {
            while (_activateEvent != null)
            {
                try
                {
                    if (_activateEvent.WaitOne())
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (MainWindow is MainWindow mw)
                            {
                                mw.RestoreFromTray();
                            }
                        });
                    }
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "VibeDesk_ActivateListener"
        };
        listenerThread.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        _instanceMutex = null;
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        // Завершаем с кодом 1 — Watchdog перезапустит приложение
        Environment.Exit(1);
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // Завершаем с кодом 1 — Watchdog перезапустит приложение
        Environment.Exit(1);
    }
}
