using System;
using System.Linq;
using System.Management;
using System.Runtime.Versioning;

namespace BatteryHud;

/// <summary>
/// Internal panel brightness goes through the WmiMonitorBrightnessMethods WMI class
/// (the same path the Windows brightness slider uses).
/// </summary>
[SupportedOSPlatform("windows")]
public static class BrightnessService
{
    private const string Scope = @"root\WMI";

    public static int GetInternal()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(Scope, "SELECT * FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    var v = mo["CurrentBrightness"];
                    if (v is not null) return Convert.ToInt32(v);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"WmiMonitorBrightness: {ex.Message}");
        }
        return -1;
    }

    /// <summary>Brightness levels the panel actually accepts (often 0..100, sometimes sparse).</summary>
    public static int[] GetInternalLevels()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(Scope, "SELECT * FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    if (mo["Level"] is byte[] levels && levels.Length > 0)
                        return levels.Select(b => (int)b).Distinct().OrderBy(x => x).ToArray();
                }
            }
        }
        catch (Exception ex) { Log.Warn($"brightness levels: {ex.Message}"); }
        return Enumerable.Range(0, 101).ToArray();
    }

    public static bool SetInternal(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher(Scope, "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    mo.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)percent });
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"WmiSetBrightness: {ex.Message}");
        }
        return false;
    }

    // ------------------------------------------------------------ live tracking

    /// <summary>
    /// Raises an event when the panel brightness changes for any reason - the F-key
    /// shortcuts, the Action Center slider, adaptive brightness, a power-plan transition.
    ///
    /// WMI publishes WmiMonitorBrightnessEvent for exactly this, so there is no need to
    /// poll: polling would either lag behind the keyboard or hammer WMI once a second.
    /// </summary>
    public sealed class BrightnessWatcher : IDisposable
    {
        private ManagementEventWatcher? _watcher;

        /// <summary>New brightness, 0-100.</summary>
        public event Action<int>? Changed;

        public BrightnessWatcher()
        {
            try
            {
                var scope = new ManagementScope(Scope);
                var query = new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent");
                _watcher = new ManagementEventWatcher(scope, query);
                _watcher.EventArrived += OnEvent;
                _watcher.Start();
            }
            catch (Exception ex)
            {
                Log.Warn($"brightness watcher: {ex.Message}");
                _watcher = null;
            }
        }

        private void OnEvent(object sender, EventArrivedEventArgs e)
        {
            try
            {
                var v = e.NewEvent["Brightness"];
                if (v is not null) Changed?.Invoke(Convert.ToInt32(v));
            }
            catch (Exception ex) { Log.Warn($"brightness event: {ex.Message}"); }
        }

        public void Dispose()
        {
            try
            {
                if (_watcher is null) return;
                _watcher.EventArrived -= OnEvent;
                _watcher.Stop();
                _watcher.Dispose();
                _watcher = null;
            }
            catch (Exception ex) { Log.Warn($"brightness watcher dispose: {ex.Message}"); }
        }
    }
}
