using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ClearWin
{
    // =====================================================================
    // STABILITY-FIX (AUDIT_STABILITY_V1 F1 + F20): Single centralized owner
    // of the system-wide Windows timer resolution.
    //
    // Before this manager, four independent owners (MainWindow._timerResActive,
    // SmartAgent._timerResRefCount, SmartAgent.ContinuousOptimization and the
    // ToolTraining tool commands) each called NtSetTimerResolution directly,
    // and the "ref-count" only ever incremented - so a desktop action or a
    // user toggle could release the 0.5ms request mid-game (micro-stutter),
    // or the global request could be left applied forever (battery drain),
    // and the non-volatile bool was written from background threads.
    //
    // Semantics:
    //   * Each caller Acquires a named owner token with the resolution it
    //     needs (100ns units: 5000 = 0.5ms, 10000 = 1ms).
    //   * The manager applies the smallest (best) resolution among all active
    //     owners and reverts to the Windows default (15.625ms) when the last
    //     owner releases.
    //   * Re-Acquiring an existing owner updates its resolution in place.
    //   * All operations are thread-safe and atomic; no caller needs its own
    //     lock or flag anymore.
    //
    // NOTE: SmartAgent.ToolTraining.cs still references the legacy
    // _timerResLock/_timerResRefCount fields (kept for compile compatibility
    // until its owning agent migrates it); it bypasses this manager by design
    // of the exclusive write scope of this fix.
    // =====================================================================
    internal static class TimerResolutionManager
    {
        private const uint TIMER_RESOLUTION_DEFAULT = 156250; // 15.625 ms (Windows default)

        [DllImport("ntdll.dll", EntryPoint = "NtSetTimerResolution")]
        private static extern int NtSetTimerResolution(uint DesiredResolution, bool SetResolution, out uint CurrentResolution);

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, uint> Owners = new Dictionary<string, uint>(StringComparer.Ordinal);
        private static uint _appliedResolution; // 0 = Windows default currently in effect

        /// <summary>True while at least one owner holds a high-resolution request.</summary>
        public static bool IsAnyActive
        {
            get { lock (Sync) return Owners.Count > 0; }
        }

        /// <summary>Resolution currently applied (100ns units); 0 when the Windows default is in effect.</summary>
        public static uint AppliedResolution
        {
            get { lock (Sync) return _appliedResolution; }
        }

        /// <summary>True when the named owner currently holds an active request.</summary>
        public static bool IsOwnerActive(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return false;
            lock (Sync) return Owners.ContainsKey(owner);
        }

        /// <summary>
        /// Registers (or updates) an owner's requested resolution and applies the
        /// best active request system-wide. Returns true on success.
        /// </summary>
        public static bool Acquire(string owner, uint resolution100Ns)
        {
            if (string.IsNullOrEmpty(owner)) return false;
            if (resolution100Ns == 0 || resolution100Ns > TIMER_RESOLUTION_DEFAULT) return false;
            lock (Sync)
            {
                Owners[owner] = resolution100Ns;
                return ApplyBestLocked();
            }
        }

        /// <summary>
        /// Releases one owner's request. If it was the last owner, the system
        /// timer reverts to the Windows default. Returns true on success.
        /// </summary>
        public static bool Release(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return true;
            lock (Sync)
            {
                bool removed = Owners.Remove(owner);
                if (removed) return ApplyBestLocked();
                return true; // nothing was held: already in the desired state
            }
        }

        /// <summary>
        /// Releases every owner and reverts the system timer to the Windows
        /// default. Used by shutdown/kill-switch paths that must never leave
        /// the machine in a modified state.
        /// </summary>
        public static void ReleaseAll()
        {
            lock (Sync)
            {
                Owners.Clear();
                ApplyBestLocked();
            }
        }

        // Applies the best (smallest) resolution among active owners, or reverts
        // to default when no owner is active. Must be called under Sync.
        private static bool ApplyBestLocked()
        {
            try
            {
                uint best = 0;
                foreach (var kv in Owners)
                {
                    if (best == 0 || kv.Value < best) best = kv.Value;
                }
                bool set = best > 0;
                uint target = set ? best : TIMER_RESOLUTION_DEFAULT;
                uint current;
                int hr = NtSetTimerResolution(target, set, out current);
                if (set)
                {
                    if (hr == 0) { _appliedResolution = target; return true; }
                    return false; // NtSetTimerResolution refused the request
                }
                _appliedResolution = 0;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}