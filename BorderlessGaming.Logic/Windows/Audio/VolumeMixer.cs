using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BorderlessGaming.Logic.Windows.Audio
{
    internal class VolumeMixer
    {
        private const uint DeviceStateActive = 0x1;

        /// <summary>
        ///     Volume (0-100) of the first audio session found for the process, or null if it has none.
        /// </summary>
        public static float? GetApplicationVolume(int pid)
        {
            float? result = null;
            ForEachSession(pid, volume =>
            {
                if (result == null && volume.GetMasterVolume(out var level) == 0)
                {
                    result = level * 100;
                }
            });
            return result;
        }

        /// <summary>
        ///     True if any audio session of the process (or its child processes) is muted, false if none is,
        ///     null if it has no audio session at all.
        /// </summary>
        public static bool? GetApplicationMute(int pid)
        {
            bool? result = null;
            ForEachSession(pid, volume =>
            {
                if (volume.GetMute(out var mute) == 0)
                {
                    result = (result ?? false) || mute;
                }
            });
            return result;
        }

        public static void SetApplicationVolume(int pid, float level)
        {
            ForEachSession(pid, volume =>
            {
                var guid = Guid.Empty;
                volume.SetMasterVolume(level / 100, ref guid);
            });
        }

        /// <summary>
        ///     Mutes or unmutes every audio session of the process and of its child processes, on every active
        ///     playback device (not only the default one, so headsets etc. are covered too).
        /// </summary>
        public static void SetApplicationMute(int pid, bool mute)
        {
            ForEachSession(pid, volume =>
            {
                var guid = Guid.Empty;
                volume.SetMute(mute, ref guid);
            });
        }

        private static void ForEachSession(int pid, Action<ISimpleAudioVolume> action)
        {
            if (pid <= 0)
            {
                return; // 0 is the system sounds session, never a game
            }
            var pids = GetProcessTree(pid);
            IMmDeviceEnumerator deviceEnumerator = null;
            IMmDeviceCollection devices = null;
            try
            {
                deviceEnumerator = (IMmDeviceEnumerator) new MMDeviceEnumerator();
                if (deviceEnumerator.EnumAudioEndpoints(EDataFlow.ERender, DeviceStateActive, out devices) != 0 ||
                    devices == null)
                {
                    return;
                }
                devices.GetCount(out var deviceCount);
                for (uint d = 0; d < deviceCount; d++)
                {
                    IMmDevice device = null;
                    IAudioSessionManager2 mgr = null;
                    IAudioSessionEnumerator sessionEnumerator = null;
                    try
                    {
                        if (devices.Item(d, out device) != 0 || device == null)
                        {
                            continue;
                        }
                        var iidIAudioSessionManager2 = typeof(IAudioSessionManager2).GUID;
                        if (device.Activate(ref iidIAudioSessionManager2, 0, IntPtr.Zero, out var o) != 0)
                        {
                            continue;
                        }
                        mgr = (IAudioSessionManager2) o;
                        if (mgr.GetSessionEnumerator(out sessionEnumerator) != 0 || sessionEnumerator == null)
                        {
                            continue;
                        }
                        sessionEnumerator.GetCount(out var count);
                        for (var i = 0; i < count; i++)
                        {
                            IAudioSessionControl2 ctl = null;
                            try
                            {
                                if (sessionEnumerator.GetSession(i, out ctl) != 0 || ctl == null)
                                {
                                    continue;
                                }
                                ctl.GetProcessId(out var cpid);
                                if (pids.Contains(cpid) && ctl is ISimpleAudioVolume volume)
                                {
                                    action(volume);
                                }
                            }
                            catch (Exception)
                            {
                                // skip this session
                            }
                            finally
                            {
                                Release(ctl);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // skip this device
                    }
                    finally
                    {
                        Release(sessionEnumerator);
                        Release(mgr);
                        Release(device);
                    }
                }
            }
            catch (Exception)
            {
                // no audio devices / audio service unavailable: nothing to do
            }
            finally
            {
                Release(devices);
                Release(deviceEnumerator);
            }
        }

        private static void Release(object comObject)
        {
            if (comObject != null && Marshal.IsComObject(comObject))
            {
                Marshal.ReleaseComObject(comObject);
            }
        }

        /// <summary>
        ///     The process plus the helper processes it started (games often play audio from a helper process).
        ///     Only children whose executable lives in the same folder as the root's count: a launcher's games are
        ///     installed elsewhere and must not be muted along with the launcher. A child must also have started
        ///     after its parent, so a reused process id can't pull in unrelated programs.
        /// </summary>
        private static HashSet<int> GetProcessTree(int rootPid)
        {
            var result = new HashSet<int> {rootPid};
            var parents = new Dictionary<int, int>();
            var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            {
                return result;
            }
            try
            {
                var entry = new ProcessEntry32 {dwSize = (uint) Marshal.SizeOf(typeof(ProcessEntry32))};
                if (Process32First(snapshot, ref entry))
                {
                    do
                    {
                        parents[(int) entry.th32ProcessID] = (int) entry.th32ParentProcessID;
                    } while (Process32Next(snapshot, ref entry));
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }

            var rootFolder = GetExecutableFolder(rootPid);
            if (rootFolder == null)
            {
                return result;
            }

            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                var parentStart = GetStartTime(parent);
                if (parentStart == null)
                {
                    continue;
                }
                foreach (var pair in parents)
                {
                    if (pair.Value != parent || result.Contains(pair.Key))
                    {
                        continue;
                    }
                    var childStart = GetStartTime(pair.Key);
                    if (childStart != null && childStart >= parentStart &&
                        IsInFolder(GetExecutableFolder(pair.Key), rootFolder))
                    {
                        result.Add(pair.Key);
                        queue.Enqueue(pair.Key);
                    }
                }
            }
            return result;
        }

        private static bool IsInFolder(string folder, string rootFolder)
        {
            if (folder == null)
            {
                return false;
            }
            return folder.Equals(rootFolder, StringComparison.OrdinalIgnoreCase) ||
                   folder.StartsWith(rootFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetExecutableFolder(int pid)
        {
            // QueryFullProcessImageName also works on 64-bit and elevated processes (MainModule doesn't)
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint) pid);
            if (handle == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                var buffer = new global::System.Text.StringBuilder(1024);
                var size = (uint) buffer.Capacity;
                if (!QueryFullProcessImageName(handle, 0, buffer, ref size))
                {
                    return null;
                }
                return global::System.IO.Path.GetDirectoryName(buffer.ToString());
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags,
            global::System.Text.StringBuilder lpExeName, ref uint lpdwSize);

        private static DateTime? GetStartTime(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    return p.StartTime;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private const uint Th32CsSnapProcess = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW", SetLastError = true)]
        private static extern bool Process32First(IntPtr hSnapshot, ref ProcessEntry32 lppe);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW", SetLastError = true)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref ProcessEntry32 lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumerator
    {
    }

    internal enum EDataFlow
    {
        ERender,
        ECapture,
        EAll,
        EDataFlowEnumCount
    }

    internal enum ERole
    {
        EConsole,
        EMultimedia,
        ECommunications,
        ERoleEnumCount
    }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMmDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMmDeviceCollection ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMmDevice ppDevice);

        // the rest is not implemented
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMmDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMmDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMmDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        // the rest is not implemented
    }

    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2
    {
        int NotImpl1();
        int NotImpl2();

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);

        // the rest is not implemented
    }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionCount, out IAudioSessionControl2 session);
    }

    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float fLevel, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolume(out float pfLevel);

        [PreserveSig]
        int SetMute(bool bMute, ref Guid eventContext);

        [PreserveSig]
        int GetMute(out bool pbMute);
    }

    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig]
        int NotImpl0();

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value,
            [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value,
            [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);

        [PreserveSig]
        int SetGroupingParam([MarshalAs(UnmanagedType.LPStruct)] Guid Override,
            [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);

        [PreserveSig]
        int NotImpl1();

        [PreserveSig]
        int NotImpl2();

        // IAudioSessionControl2
        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int GetProcessId(out int pRetVal);

        [PreserveSig]
        int IsSystemSoundsSession();

        [PreserveSig]
        int SetDuckingPreference(bool optOut);
    }
}