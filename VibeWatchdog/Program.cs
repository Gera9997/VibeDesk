using System;
using System.Diagnostics;
using System.IO;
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
    static void Main()
    {
        // Скрываем окно консоли — работаем как невидимый фоновый процесс
        var hWnd = GetConsoleWindow();
        if (hWnd != IntPtr.Zero)
            ShowWindow(hWnd, SW_HIDE);

        string myDir   = Path.GetDirectoryName(Environment.ProcessPath) ?? AppDomain.CurrentDomain.BaseDirectory;
        string targetPath = Path.Combine(myDir, TargetExeName);

        if (!File.Exists(targetPath))
        {
            ShowError($"Не найден файл: {targetPath}\n\nУбедитесь, что {TargetExeName} находится в той же папке, что и VibeWatchdog.exe.");
            return;
        }

        int restartCount = 0;

        while (true)
        {
            var startTime = DateTime.UtcNow;

            int exitCode = LaunchAndWait(targetPath);

            // Штатное закрытие пользователем — выходим без перезапуска
            if (exitCode == 0)
                return;

            // Если прожил дольше ResetWindowSec — считаем что всё было хорошо,
            // обнуляем счётчик аварийных перезапусков
            if ((DateTime.UtcNow - startTime).TotalSeconds >= ResetWindowSec)
                restartCount = 0;

            restartCount++;

            // Защита от бесконечной петли быстрых сбоев
            if (restartCount > MaxRestartCount)
            {
                ShowError($"VibeDesk аварийно завершился {MaxRestartCount} раз подряд.\n\n" +
                          $"Автоматический перезапуск остановлен.\n" +
                          $"Последний код выхода: {exitCode}");
                return;
            }

            // Пауза перед перезапуском
            Thread.Sleep(RestartDelayMs);
        }
    }

    /// <summary>
    /// Запускает VibeDesk.exe и ждёт его завершения. Возвращает exit code.
    /// </summary>
    private static int LaunchAndWait(string path)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName        = path,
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
        // Показываем консоль для отображения ошибки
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
