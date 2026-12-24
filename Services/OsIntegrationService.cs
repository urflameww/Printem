using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using Printem.Core;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Printem.Services;

/// <summary>
/// Manages Windows shell integration, per-user PDF opener registration, opt-in startup,
/// lightweight background memory trimming, single-instance IPC, system tray, and bounds clamping.
/// Never modifies Windows startup or file associations automatically on launch.
/// </summary>
public sealed class OsIntegrationService : IDisposable
{
    private const string StartupRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "Printem";

    private const string AppPathsSubKey = @"Software\Microsoft\Windows\CurrentVersion\App Paths\Printem.exe";
    private const string ApplicationsSubKey = @"Software\Classes\Applications\Printem.exe";
    private const string PdfProgIdSubKey = @"Software\Classes\Printem.PDF";
    private const string PdfOpenWithProgidsSubKey = @"Software\Classes\.pdf\OpenWithProgids";
    private const string CapabilitiesSubKey = @"Software\Printem\Capabilities";
    private const string PrintemRootSubKey = @"Software\Printem";
    private const string RegisteredAppsSubKey = @"Software\RegisteredApplications";
    private const string PdfProgIdName = "Printem.PDF";

    private readonly IAppLogger _logger;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ContextMenuStrip? _trayMenu;
    private Drawing.Icon? _trayIconGraphic;
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _pipeCts;
    private Task? _pipeServerTask;
    private bool _disposed;

    public OsIntegrationService(IAppLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool HasTrayIcon => _trayIcon is not null;

    // ------------------------------------------------------------------
    // Single-Instance IPC (Mutex + Per-User Named Pipe)
    // ------------------------------------------------------------------

    private static string GetPerUserToken()
    {
        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrWhiteSpace(sid))
            {
                return sid.Replace("-", "_", StringComparison.Ordinal);
            }
        }
        catch
        {
            // Fallback to username below
        }

        string user = Environment.UserName;
        return string.IsNullOrWhiteSpace(user) ? "Default" : Uri.EscapeDataString(user);
    }

    private static string GetMutexName() => $@"Local\Printem_SingleInstance_{GetPerUserToken()}";
    private static string GetPipeName() => $"Printem_Pipe_{GetPerUserToken()}";

    /// <summary>
    /// Attempts to claim the per-user single-instance mutex. If another Printem instance is
    /// already running, forwards CLI arguments over a local named pipe and returns true.
    /// </summary>
    public bool TryAcquireOrForwardToExisting(IReadOnlyList<string> args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, name: GetMutexName(), out bool createdNew);
            if (createdNew)
            {
                _ownsMutex = true;
                return false;
            }

            // Another instance owns the mutex — forward args and exit fast
            _instanceMutex.Dispose();
            _instanceMutex = null;

            using var client = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.Out);
            client.Connect(timeout: 1200);
            string payload = JsonSerializer.Serialize(args);
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("OsIntegration", "Single-instance forwarding failed; continuing standalone launch.", ex);
            return false;
        }
    }

    public void StartSingleInstancePipeServer(Action<IReadOnlyList<string>> onArgsReceived)
    {
        ArgumentNullException.ThrowIfNull(onArgsReceived);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_pipeServerTask is not null)
        {
            return;
        }

        _pipeCts = new CancellationTokenSource();
        CancellationToken ct = _pipeCts.Token;
        string pipeName = GetPipeName();

        _pipeServerTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 2,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    using var ms = new MemoryStream();
                    await server.CopyToAsync(ms, ct).ConfigureAwait(false);
                    string json = Encoding.UTF8.GetString(ms.ToArray());

                    string[]? received = null;
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        received = JsonSerializer.Deserialize<string[]>(json);
                    }

                    onArgsReceived(received ?? Array.Empty<string>());
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("OsIntegration", "Single-instance pipe listener encountered an error.", ex);
                    try
                    {
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }, ct);
    }

    // ------------------------------------------------------------------
    // Opt-In Windows Startup Registration
    // ------------------------------------------------------------------

    /// <summary>
    /// Checks whether the Printem entry currently exists under HKCU Run.
    /// </summary>
    public bool IsStartupEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegPath, writable: false);
            object? val = key?.GetValue(StartupValueName);
            return val is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("OsIntegration", "Failed to read Windows startup registry key.", ex);
            return false;
        }
    }

    public bool SetStartupEnabled(bool enable, out string? error) =>
        SetStartupEnabled(enable, startInTray: true, out error);

    /// <summary>
    /// Explicitly enables or disables launch at Windows startup under HKCU Run.
    /// Should only be invoked in response to an explicit user toggle.
    /// </summary>
    public bool SetStartupEnabled(bool enable, bool startInTray, out string? error)
    {
        error = null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegPath, writable: true)
                                    ?? Registry.CurrentUser.CreateSubKey(StartupRegPath, writable: true);
            if (key is null)
            {
                error = "Unable to open HKCU startup registry key.";
                _logger.LogError("OsIntegration", error);
                return false;
            }

            if (enable)
            {
                string? exePath = ResolveExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    error = "Could not determine Printem executable path for startup registration.";
                    _logger.LogError("OsIntegration", error);
                    return false;
                }

                string command = startInTray ? $"\"{exePath}\" --tray" : $"\"{exePath}\"";
                key.SetValue(StartupValueName, command, RegistryValueKind.String);
                _logger.LogInfo("OsIntegration", $"Enabled Windows startup registration: {command}");
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
                _logger.LogInfo("OsIntegration", "Disabled Windows startup registration.");
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError("OsIntegration", $"Failed to {(enable ? "enable" : "disable")} Windows startup registration.", ex);
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Per-User Default PDF Opener / "Open with" Registration
    // ------------------------------------------------------------------

    public bool IsPdfOpenerRegistered()
    {
        try
        {
            using RegistryKey? regApps = Registry.CurrentUser.OpenSubKey(RegisteredAppsSubKey, writable: false);
            bool hasCap = regApps?.GetValue("Printem") is string s && !string.IsNullOrWhiteSpace(s);
            using RegistryKey? cmdKey = Registry.CurrentUser.OpenSubKey($@"{PdfProgIdSubKey}\shell\open\command", writable: false);
            bool hasCmd = cmdKey?.GetValue(null) is string cmd && !string.IsNullOrWhiteSpace(cmd);
            return hasCap && hasCmd;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("OsIntegration", "Failed checking PDF opener registration.", ex);
            return false;
        }
    }

    /// <summary>
    /// Registers Printem under HKCU (no admin required) as a PDF application handler,
    /// adding it to Explorer "Open with", App Paths, and Windows Default Apps.
    /// </summary>
    public bool RegisterAsPdfOpener(out string? error)
    {
        error = null;
        string? exePath = ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "Could not locate Printem.exe. Publish or run the compiled executable first.";
            _logger.LogError("OsIntegration", error);
            return false;
        }

        string? exeDir = Path.GetDirectoryName(exePath);

        try
        {
            // 1. Applications\Printem.exe
            using (RegistryKey appKey = Registry.CurrentUser.CreateSubKey(ApplicationsSubKey, writable: true))
            {
                appKey.SetValue("FriendlyAppName", "Printem", RegistryValueKind.String);
                using RegistryKey iconKey = appKey.CreateSubKey("DefaultIcon", writable: true);
                iconKey.SetValue(null, $"\"{exePath}\",0", RegistryValueKind.String);
                using RegistryKey cmdKey = appKey.CreateSubKey(@"shell\open\command", writable: true);
                cmdKey.SetValue(null, $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
                using RegistryKey supKey = appKey.CreateSubKey("SupportedTypes", writable: true);
                supKey.SetValue(".pdf", string.Empty, RegistryValueKind.String);
            }

            // 2. Printem.PDF ProgId & .pdf\OpenWithProgids
            using (RegistryKey progKey = Registry.CurrentUser.CreateSubKey(PdfProgIdSubKey, writable: true))
            {
                progKey.SetValue(null, "Printem PDF Document", RegistryValueKind.String);
                using RegistryKey iconKey = progKey.CreateSubKey("DefaultIcon", writable: true);
                iconKey.SetValue(null, $"\"{exePath}\",0", RegistryValueKind.String);
                using RegistryKey cmdKey = progKey.CreateSubKey(@"shell\open\command", writable: true);
                cmdKey.SetValue(null, $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
            }

            using (RegistryKey openWithKey = Registry.CurrentUser.CreateSubKey(PdfOpenWithProgidsSubKey, writable: true))
            {
                openWithKey.SetValue(PdfProgIdName, string.Empty, RegistryValueKind.String);
            }

            // 3. Capabilities + RegisteredApplications (Windows Default Apps UI)
            using (RegistryKey capKey = Registry.CurrentUser.CreateSubKey(CapabilitiesSubKey, writable: true))
            {
                capKey.SetValue("ApplicationName", "Printem", RegistryValueKind.String);
                capKey.SetValue("ApplicationDescription", "Minimal document & imposition print workbench for PDFs, images, and code.", RegistryValueKind.String);
                using RegistryKey assocKey = capKey.CreateSubKey("FileAssociations", writable: true);
                assocKey.SetValue(".pdf", PdfProgIdName, RegistryValueKind.String);
            }

            using (RegistryKey regApps = Registry.CurrentUser.CreateSubKey(RegisteredAppsSubKey, writable: true))
            {
                regApps.SetValue("Printem", CapabilitiesSubKey, RegistryValueKind.String);
            }

            // 4. App Paths (Win+R "printem")
            using (RegistryKey appPaths = Registry.CurrentUser.CreateSubKey(AppPathsSubKey, writable: true))
            {
                appPaths.SetValue(null, exePath, RegistryValueKind.String);
                if (!string.IsNullOrWhiteSpace(exeDir))
                {
                    appPaths.SetValue("Path", exeDir, RegistryValueKind.String);
                }
            }

            NotifyShellAssociationsChanged();
            _logger.LogInfo("OsIntegration", $"Registered Printem as a per-user PDF opener ('{exePath}').");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError("OsIntegration", "Failed registering Printem as PDF opener.", ex);
            return false;
        }
    }

    public bool UnregisterPdfOpener(out string? error)
    {
        error = null;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(ApplicationsSubKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(PdfProgIdSubKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(PrintemRootSubKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(AppPathsSubKey, throwOnMissingSubKey: false);

            using (RegistryKey? openWithKey = Registry.CurrentUser.OpenSubKey(PdfOpenWithProgidsSubKey, writable: true))
            {
                openWithKey?.DeleteValue(PdfProgIdName, throwOnMissingValue: false);
            }

            using (RegistryKey? regApps = Registry.CurrentUser.OpenSubKey(RegisteredAppsSubKey, writable: true))
            {
                regApps?.DeleteValue("Printem", throwOnMissingValue: false);
            }

            NotifyShellAssociationsChanged();
            _logger.LogInfo("OsIntegration", "Unregistered Printem PDF file associations.");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError("OsIntegration", "Failed unregistering Printem PDF associations.", ex);
            return false;
        }
    }

    /// <summary>
    /// Registers Printem as a PDF handler and opens Windows Default Apps directly on .pdf
    /// so the user can set Printem as default (Windows restricts silent UserChoice overwrites).
    /// </summary>
    public bool OpenDefaultPdfSettings(out string? error)
    {
        if (!RegisterAsPdfOpener(out error))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:defaultapps?fileExtension=.pdf",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "ms-settings:defaultapps",
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _logger.LogError("OsIntegration", "Failed opening Windows Default Apps settings.", ex);
                return false;
            }
        }
    }

    // ------------------------------------------------------------------
    // Background Memory Trimming (Lightweight Tray Footprint)
    // ------------------------------------------------------------------

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private static void NotifyShellAssociationsChanged()
    {
        try
        {
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Non-fatal shell notification
        }
    }

    public void TrimBackgroundMemory()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            using Process proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("OsIntegration", "Working-set trim warning (non-fatal).", ex);
        }
    }

    // ------------------------------------------------------------------
    // Explorer Reveal, System Tray & Window Bounds
    // ------------------------------------------------------------------

    /// <summary>
    /// Opens Windows Explorer and selects the specified file if it exists (or its parent directory if missing).
    /// </summary>
    public bool RevealInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            _logger.LogWarning("OsIntegration", "RevealInExplorer called with empty path.");
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(filePath);
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{fullPath}\"",
                    UseShellExecute = true
                });
                return true;
            }

            string? parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{parentDir}\"",
                    UseShellExecute = true
                });
                return true;
            }

            _logger.LogWarning("OsIntegration", $"Cannot reveal missing path in Explorer: '{fullPath}'.");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError("OsIntegration", $"Failed to reveal '{filePath}' in Explorer.", ex);
            return false;
        }
    }

    /// <summary>
    /// Creates and displays the Windows system tray icon with context actions.
    /// </summary>
    public void CreateTrayIcon(Stream iconStream, Action onShow, Action onOpenFile, Action onExit)
    {
        ArgumentNullException.ThrowIfNull(iconStream);
        ArgumentNullException.ThrowIfNull(onShow);
        ArgumentNullException.ThrowIfNull(onOpenFile);
        ArgumentNullException.ThrowIfNull(onExit);

        ObjectDisposedException.ThrowIf(_disposed, this);

        DisposeTrayIcon();

        try
        {
            using var mem = new MemoryStream();
            if (iconStream.CanSeek)
            {
                iconStream.Position = 0;
            }
            iconStream.CopyTo(mem);
            mem.Position = 0;

            _trayIconGraphic = new Drawing.Icon(mem);

            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Open Printem", null, (_, _) => onShow());
            menu.Items.Add("Open File...", null, (_, _) => onOpenFile());
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Exit Printem", null, (_, _) => onExit());
            _trayMenu = menu;

            _trayIcon = new WinForms.NotifyIcon
            {
                Icon = _trayIconGraphic,
                Text = "Printem",
                Visible = true,
                ContextMenuStrip = menu
            };
            _trayIcon.DoubleClick += (_, _) => onShow();

            _logger.LogInfo("OsIntegration", "Created system tray icon.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("OsIntegration", "Failed to create system tray icon.", ex);
            DisposeTrayIcon();
        }
    }

    public void ShowTrayBalloon(string title, string message, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Info, int timeoutMs = 2200)
    {
        if (_trayIcon is null)
        {
            return;
        }

        try
        {
            _trayIcon.ShowBalloonTip(timeoutMs, title, message, icon);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("OsIntegration", "Failed to display tray balloon tip.", ex);
        }
    }

    public void DisposeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("OsIntegration", "Error while disposing NotifyIcon.", ex);
            }
            _trayIcon = null;
        }

        if (_trayMenu is not null)
        {
            try
            {
                _trayMenu.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("OsIntegration", "Error while disposing tray context menu.", ex);
            }
            _trayMenu = null;
        }

        if (_trayIconGraphic is not null)
        {
            try
            {
                _trayIconGraphic.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("OsIntegration", "Error while disposing tray icon graphic.", ex);
            }
            _trayIconGraphic = null;
        }
    }

    public Rect ClampWindowBounds(double? left, double? top, double width, double height, double minWidth = 640, double minHeight = 480)
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vWidth = Math.Max(320.0, SystemParameters.VirtualScreenWidth);
        double vHeight = Math.Max(240.0, SystemParameters.VirtualScreenHeight);

        double safeMinW = Math.Min(minWidth, vWidth);
        double safeMinH = Math.Min(minHeight, vHeight);

        double clampedW = double.IsFinite(width) ? Math.Clamp(width, safeMinW, vWidth) : Math.Min(1280.0, vWidth);
        double clampedH = double.IsFinite(height) ? Math.Clamp(height, safeMinH, vHeight) : Math.Min(840.0, vHeight);

        double maxLeft = vLeft + Math.Max(0.0, vWidth - clampedW);
        double maxTop = vTop + Math.Max(0.0, vHeight - clampedH);

        Rect workArea = SystemParameters.WorkArea;
        double defaultLeft = workArea.Left + Math.Max(0.0, (workArea.Width - clampedW) / 2.0);
        double defaultTop = workArea.Top + Math.Max(0.0, (workArea.Height - clampedH) / 2.0);

        double rawLeft = left is double l && double.IsFinite(l) ? l : defaultLeft;
        double rawTop = top is double t && double.IsFinite(t) ? t : defaultTop;

        double clampedLeft = Math.Clamp(rawLeft, vLeft, maxLeft);
        double clampedTop = Math.Clamp(rawTop, vTop, maxTop);

        return new Rect(clampedLeft, clampedTop, clampedW, clampedH);
    }

    public void ApplyWindowBounds(Window window, double? left, double? top, double width, double height, bool isMaximized)
    {
        ArgumentNullException.ThrowIfNull(window);

        Rect clamped = ClampWindowBounds(left, top, width, height, window.MinWidth > 0 ? window.MinWidth : 640, window.MinHeight > 0 ? window.MinHeight : 480);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = clamped.Left;
        window.Top = clamped.Top;
        window.Width = clamped.Width;
        window.Height = clamped.Height;
        window.WindowState = isMaximized ? WindowState.Maximized : WindowState.Normal;
    }

    public static string? ResolveExecutablePath()
    {
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) &&
            !Path.GetFileName(exePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(exePath))
        {
            return exePath;
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "Printem.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pipeCts?.Cancel();
        _pipeCts?.Dispose();
        _pipeCts = null;

        if (_ownsMutex && _instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException ex)
            {
                _logger.LogWarning("OsIntegration", "Mutex release warning during shutdown.", ex);
            }
            _ownsMutex = false;
        }
        _instanceMutex?.Dispose();
        _instanceMutex = null;

        DisposeTrayIcon();
    }
}
