using System;
using System.Windows;
using System.Windows.Threading;

namespace VibeDesk;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    public App()
    {
        // Перехватываем необработанные исключения в UI-потоке
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Перехватываем необработанные исключения в фоновых потоках
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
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

