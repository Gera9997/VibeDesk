using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace VibeWatchdog;

/// <summary>
/// VibeWatchdog — сторожевой процесс для VibeDesk.
/// Запускает VibeDesk.exe из той же папки и автоматически перезапускает его при сбое.
/// Если VibeDesk завершился штатно (exit code = 0) — не перезапускает.
/// </summary>
internal class Program
{
    private const string TargetExeName = "VibeDesk.exe";
    private const string WatchdogMutexName = "Local\\VibeDesk_Watchdog_Mutex";
    private const int RestartDelayMs   = 3_000; // пауза перед перезапуском (мс)
    private const int MaxRestartCount  = 10;     // защита от бесконечного цикла сбоев
    private const int ResetWindowSec   = 60;     // если прожил дольше этого — сбрасываем счётчик

    // --- Win32: скрытие окна консоли ---
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    private const int SW_HIDE = 0;

    [STAThread]
    static void Main(string[] args)
    {
        // Скрываем окно консоли — работаем как невидимый фоновый процесс
        var hWnd = GetConsoleWindow();
        if (hWnd != IntPtr.Zero)
            ShowWindow(hWnd, SW_HIDE);

        using var watchdogMutex = new Mutex(true, WatchdogMutexName, out bool isFirstWatchdog);
        string myDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppDomain.CurrentDomain.BaseDirectory;
        string targetPath = Path.Combine(myDir, TargetExeName);

        if (!File.Exists(targetPath))
        {
            ShowError($"Не найден файл: {targetPath}\n\nУбедитесь, что {TargetExeName} находится в той же папке, что и VibeWatchdog.exe.");
            return;
        }

        if (!isFirstWatchdog)
        {
            // Сторож уже запущен: просто запускаем VibeDesk.exe, чтобы он развернул существующее окно, и выходим.
            LaunchAndWait(targetPath, args);
            return;
        }

        int restartCount = 0;
        string[] currentArgs = args;

        while (true)
        {
            var startTime = DateTime.UtcNow;

            int exitCode = LaunchAndWait(targetPath, currentArgs);

            // Штатное закрытие пользователем или обновление — выходим без перезапуска
            if (exitCode == 0)
                return;

            // После аварийного перезапуска сохраняем --minimized если оно было передано
            if ((DateTime.UtcNow - startTime).TotalSeconds >= ResetWindowSec)
                restartCount = 0;

            restartCount++;

            if (restartCount > MaxRestartCount)
            {
                ShowError($"VibeDesk аварийно завершился {MaxRestartCount} раз подряд.\n\n" +
                          $"Автоматический перезапуск остановлен.\n" +
                          $"Последний код выхода: {exitCode}");
                return;
            }

            Thread.Sleep(RestartDelayMs);
        }
    }

    private static int LaunchAndWait(string path, string[] args)
    {
        try
        {
            string joinedArgs = args.Length > 0
                ? string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))
                : string.Empty;

            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = joinedArgs,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
                UseShellExecute = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return -1;

            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void ShowError(string message)
    {
        var hWnd = GetConsoleWindow();
        if (hWnd != IntPtr.Zero)
            ShowWindow(hWnd, 1); // SW_SHOW

        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[VibeWatchdog] " + message);
        Console.ResetColor();
        Console.WriteLine("\nНажмите любую клавишу для выхода...");
        Console.ReadKey();
    }
}
