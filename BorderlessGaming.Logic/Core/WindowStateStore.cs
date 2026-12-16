using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using BorderlessGaming.Logic.Models;
using BorderlessGaming.Logic.System;
using BorderlessGaming.Logic.Windows;
using ProtoBuf;

namespace BorderlessGaming.Logic.Core
{
    /// <summary>
    ///     What a window looked like before we made it borderless, saved to disk so the window can still be
    ///     restored after Borderless Gaming is closed and started again (as long as the window still exists).
    /// </summary>
    [ProtoContract]
    public class SavedWindowState
    {
        [ProtoMember(1)] public long WindowHandle { get; set; }
        [ProtoMember(2)] public int ProcessId { get; set; }

        // Process start time (UTC ticks), so a reused process id / window handle isn't mistaken for the same window
        [ProtoMember(3)] public long ProcessStartTicks { get; set; }

        [ProtoMember(4)] public uint StyleStandard { get; set; }
        [ProtoMember(5)] public uint StyleExtended { get; set; }
        [ProtoMember(6)] public int X { get; set; }
        [ProtoMember(7)] public int Y { get; set; }
        [ProtoMember(8)] public int Width { get; set; }
        [ProtoMember(9)] public int Height { get; set; }
        [ProtoMember(10)] public int Attempts { get; set; }
    }

    [ProtoContract]
    public class SavedWindowStates
    {
        [ProtoMember(1)] public List<SavedWindowState> Windows { get; set; } = new List<SavedWindowState>();
    }

    public static class WindowStateStore
    {
        private static readonly object Sync = new object();
        private static List<SavedWindowState> _states;

        private static string StorePath => Path.Combine(AppEnvironment.DataPath, "windows.bin");

        private static long StartTicks(ProcessDetails pd)
        {
            try
            {
                return pd.Proc?.StartTime.ToUniversalTime().Ticks ?? 0;
            }
            catch (Exception)
            {
                return 0; // not accessible: match on handle + process id only
            }
        }

        private static bool SameWindow(SavedWindowState s, ProcessDetails pd)
        {
            try
            {
                if (s.WindowHandle != pd.WindowHandle.ToInt64() || s.ProcessId != pd.Proc?.Id)
                {
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
            var ticks = StartTicks(pd);
            return s.ProcessStartTicks == 0 || ticks == 0 || s.ProcessStartTicks == ticks;
        }

        private static List<SavedWindowState> States
        {
            get
            {
                if (_states != null)
                {
                    return _states;
                }
                _states = new List<SavedWindowState>();
                try
                {
                    if (File.Exists(StorePath))
                    {
                        using (var stream = File.OpenRead(StorePath))
                        {
                            _states = Serializer.Deserialize<SavedWindowStates>(stream)?.Windows ??
                                      new List<SavedWindowState>();
                        }
                    }
                }
                catch (Exception)
                {
                    _states = new List<SavedWindowState>();
                }
                // windows that were closed since we last ran are of no use any more
                _states.RemoveAll(s => !Native.IsWindow(new IntPtr(s.WindowHandle)));
                return _states;
            }
        }

        private static void Save()
        {
            try
            {
                var tempPath = StorePath + ".tmp";
                using (var stream = File.Create(tempPath))
                {
                    Serializer.Serialize(stream, new SavedWindowStates {Windows = _states});
                }
                if (File.Exists(StorePath))
                {
                    File.Delete(StorePath);
                }
                File.Move(tempPath, StorePath);
            }
            catch (Exception)
            {
                // not critical: we only lose the ability to restore after a restart
            }
        }

        /// <summary>
        ///     Remember the original look of a window we just made borderless.
        /// </summary>
        public static void Remember(ProcessDetails pd)
        {
            if (pd == null || !pd.MadeBorderless || pd.OriginalStyleFlagsStandard == 0)
            {
                return;
            }
            lock (Sync)
            {
                try
                {
                    var states = States;
                    states.RemoveAll(s => SameWindow(s, pd) || !Native.IsWindow(new IntPtr(s.WindowHandle)));
                    states.Add(new SavedWindowState
                    {
                        WindowHandle = pd.WindowHandle.ToInt64(),
                        ProcessId = pd.Proc.Id,
                        ProcessStartTicks = StartTicks(pd),
                        StyleStandard = (uint) pd.OriginalStyleFlagsStandard,
                        StyleExtended = (uint) pd.OriginalStyleFlagsExtended,
                        X = pd.OriginalLocation.X,
                        Y = pd.OriginalLocation.Y,
                        Width = pd.OriginalLocation.Width,
                        Height = pd.OriginalLocation.Height,
                        Attempts = pd.MadeBorderlessAttempts
                    });
                    Save();
                }
                catch (Exception)
                {
                    // ignored
                }
            }
        }

        /// <summary>
        ///     The window was restored: nothing to remember any more.
        /// </summary>
        public static void Forget(ProcessDetails pd)
        {
            if (pd == null)
            {
                return;
            }
            lock (Sync)
            {
                if (States.RemoveAll(s => SameWindow(s, pd)) > 0)
                {
                    Save();
                }
            }
        }

        /// <summary>
        ///     If this window was made borderless by an earlier run, give its ProcessDetails the saved original
        ///     look back so it can be restored.
        /// </summary>
        public static void TryApply(ProcessDetails pd)
        {
            if (pd == null || pd.MadeBorderless)
            {
                return;
            }
            lock (Sync)
            {
                var saved = States.FirstOrDefault(s => SameWindow(s, pd));
                if (saved == null)
                {
                    return;
                }
                pd.MadeBorderless = true;
                pd.MadeBorderlessAttempts = saved.Attempts;
                pd.OriginalStyleFlagsStandard = (WindowStyleFlags) saved.StyleStandard;
                pd.OriginalStyleFlagsExtended = (WindowStyleFlags) saved.StyleExtended;
                pd.OriginalLocation = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
            }
        }
    }
}
