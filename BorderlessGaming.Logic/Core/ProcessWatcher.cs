using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using BorderlessGaming.Logic.Extensions;
using BorderlessGaming.Logic.Models;
using BorderlessGaming.Logic.System.Utilities;
using BorderlessGaming.Logic.Windows;

namespace BorderlessGaming.Logic.Core
{


    public class ProcessWatcher
    {
        private readonly Form _form;
        private CancellationTokenSource _watcherToken;
        private Action<ProcessDetails, bool> _callback;
        private Action _resetCallback;

        //Holds a list of process details 
        public List<ProcessDetails> Processes { get; }

        public bool AutoHandleFavorites { get; set; }

        // Serializes every pass over Processes (the 3s watcher loop and manual refreshes),
        // so two passes can't both decide a window is new and add it twice.
        private readonly SemaphoreSlim _updateGate = new SemaphoreSlim(1, 1);

        // Borderless windows whose ProcessDetails was dropped while the window still exists (list refresh,
        // title change). When the window is listed again its new ProcessDetails takes over the saved state,
        // otherwise "restore" would no longer know the window's original styles and position.
        private readonly Dictionary<IntPtr, ProcessDetails> _borderlessCarryOver = new Dictionary<IntPtr, ProcessDetails>();

        public ProcessWatcher(Form form)
        {
            _form = form;
            AutoHandleFavorites = true;
            Processes = new List<ProcessDetails>();
        }

        public ProcessDetails FromHandle(IntPtr hCurrentActiveWindow)
        {
            return Processes.ToList().FirstOrDefault(pd => pd.WindowHandle == hCurrentActiveWindow);
        }


        /// <summary>
        ///     Forgets every known window, clears the UI list (through the reset callback) and rescans.
        ///     The returned task completes when the rescan has finished.
        /// </summary>
        public Task Refresh()
        {
            return Task.Run(async () =>
            {
                await _updateGate.WaitAsync();
                try
                {
                    foreach (var pd in Processes.Where(p => p.MadeBorderless))
                    {
                        RememberBorderlessState(pd);
                    }
                    Processes.Clear();
                    _resetCallback?.Invoke();
                    await UpdateProcesses();
                }
                finally
                {
                    _updateGate.Release();
                }
            });
        }

        public void Start(Action<ProcessDetails, bool> callback, Action resetCallback)
        {
            _callback = callback;
            _resetCallback = resetCallback;
            _watcherToken = new CancellationTokenSource();
            Task.Factory.StartNew(Watch, _watcherToken.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private async void Watch()
        {
            while (!_watcherToken.IsCancellationRequested)
            {
                List<ProcessDetails> snapshot;
                await _updateGate.WaitAsync();
                try
                {
                    await UpdateProcesses();
                    snapshot = Processes.ToList();
                }
                catch
                {
                    snapshot = new List<ProcessDetails>();
                }
                finally
                {
                    _updateGate.Release();
                }
                if (AutoHandleFavorites)
                {
                    // check favorites against the cache
                    foreach (var pd in snapshot)
                    {
                        foreach (var favProcess in Config.Instance.Favorites.ToList())
                        {
                            // one failing favorite must not stop the others from being applied
                            try
                            {
                                if (favProcess.Matches(pd))
                                {
                                    favProcess.IsRunning = true;
                                    favProcess.RunningId = pd.Proc.Id;
                                    await RemoveBorder(pd, favProcess);
                                }
                            }
                            catch
                            {
                                // ignored
                            }
                        }
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds((Config.Instance.AppSettings.SlowWindowDetection ? 10 : 3)));
            }
        }

        /// <summary>
        ///     remove the menu, resize the window, remove border, and maximize
        /// </summary>
        public async Task RemoveBorder(ProcessDetails pd, Favorite favDetails = null, bool overrideTimeout = false)
        {
            if (favDetails != null && favDetails.DelayBorderless && overrideTimeout == false && !pd.MadeBorderless)
            {
                // Wait 10 seconds after first seeing the window before removing the border. The watcher calls us
                // every few seconds, so just skip until the time has passed instead of blocking the watcher.
                if (pd.BorderlessDelayUntil == null)
                {
                    pd.BorderlessDelayUntil = DateTime.Now.AddSeconds(10);
                }
                if (DateTime.Now < pd.BorderlessDelayUntil)
                {
                    return;
                }
            }

            // If a Favorite screen exists, use the Rect from that, instead
            if (favDetails?.FavScreen != null)
            {
                await RemoveBorder_ToSpecificRect(pd, PRectangle.ToRectangle(favDetails.FavScreen), favDetails,
                    true);
                return;
            }
            await Manipulation.MakeWindowBorderless(pd, _form, pd.WindowHandle, new Rectangle(), favDetails ?? Favorite.FromWindow(pd));
        }

        /// <summary>
        ///     remove the menu, resize the window, remove border, and maximize
        /// </summary>
        public async Task RemoveBorder_ToSpecificScreen(IntPtr hWnd, Screen screen, Favorite favDetails = null,
            bool overrideTimeout = false)
        {
            var pd = FromHandle(hWnd);
            await Manipulation.MakeWindowBorderless(pd, _form, hWnd, screen.Bounds, favDetails ?? Favorite.FromWindow(pd));
        }

        /// <summary>
        ///     remove the menu, resize the window, remove border, and maximize
        /// </summary>
        public async Task RemoveBorder_ToSpecificRect(IntPtr hWnd, Rectangle targetFrame, Favorite favDetails = null,
            bool overrideTimeout = false)
        {
            var pd = FromHandle(hWnd);
            await Manipulation.MakeWindowBorderless(pd, _form, hWnd, targetFrame, favDetails ?? Favorite.FromWindow(pd));
        }

        private void RememberBorderlessState(ProcessDetails pd)
        {
            var hWnd = pd.WindowHandle;
            if (hWnd != IntPtr.Zero)
            {
                _borderlessCarryOver[hWnd] = pd;
            }
        }

        private void RestoreBorderlessState(ProcessDetails pd)
        {
            if (!_borderlessCarryOver.TryGetValue(pd.WindowHandle, out var previous))
            {
                // not seen in this run: maybe an earlier run of Borderless Gaming made it borderless
                WindowStateStore.TryApply(pd);
                return;
            }
            _borderlessCarryOver.Remove(pd.WindowHandle);
            try
            {
                if (previous.Proc?.Id == pd.Proc?.Id)
                {
                    pd.CopyBorderlessStateFrom(previous);
                }
            }
            catch
            {
                // ignored
            }
        }

        /// <summary>
        ///     Handle a removed process
        /// </summary>
        /// <param name="pd"></param>
        private void HandlePrunedProcess(ProcessDetails pd)
        {
            // If we made this process borderless at some point, then check for a favorite that matches and undo
            // some stuff to Windows.
            foreach (var fav in Config.Instance.Favorites)
            {
                if (fav.Matches(pd))
                {
                    fav.IsRunning = false;
                    if (fav.HideWindowsTaskbar)
                    {
                        Manipulation.ToggleWindowsTaskbarVisibility(Boolstate.True);
                    }
                    if (fav.HideMouseCursor)
                    {
                        Manipulation.ToggleMouseCursorVisibility(_form, Boolstate.True);
                    }
                }
            }
        }

        private async Task UpdateProcesses()
        {
            if (!AutoHandleFavorites)
            {
                if (_form != null)
                {
                    if (_form.WindowState == FormWindowState.Minimized || !_form.Visible)
                    {
                        return;
                    }
                }
            }
            foreach (var process in Processes.ToList())
            {
                var shouldBePruned = process.IsGone;
                if (!shouldBePruned)
                {
                    var currentTitle = "";

                    if (!process.NoAccess)
                    {
                        await TaskUtilities.StartTaskAndWait(() => { currentTitle = Native.GetWindowTitle(process.WindowHandle); },
                            Config.Instance.AppSettings.SlowWindowDetection ? 10 : 2); shouldBePruned = process.WindowTitle != currentTitle;
                    }
                }
                if (shouldBePruned)
                {
                    if (process.MadeBorderless)
                    {
                        if (process.IsGone)
                        {
                            HandlePrunedProcess(process);
                        }
                        else
                        {
                            // same window, just a new title: keep what we need to restore it later
                            RememberBorderlessState(process);
                        }
                    }
                    // remove this exact entry; looking it up by window handle could hit a different entry
                    Processes.Remove(process);
                    _callback(process, true);
                }
            }
            Native.QueryProcessesWithWindows(pd =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(pd?.Proc?.ProcessName))
                    {
                        if (Config.Instance.IsHidden(pd?.Proc?.ProcessName))
                        {
                            return;
                        }
                        if (Processes.Select(p => p.Proc.Id).Contains(pd.Proc.Id) &&
                            Processes.Select(p => p.WindowTitle).Contains(pd.WindowTitle))
                        {
                            return;
                        }
                        RestoreBorderlessState(pd);
                        Processes.Add(pd);
                        _callback(pd, false);
                    }
                }
                catch (Exception)
                {
                    _callback(null, false);
                }
            }, Processes.Where(p => p.WindowHandle != IntPtr.Zero).Select(p => p.WindowHandle).ToList());

            // forget saved state of windows that no longer exist
            foreach (var hWnd in _borderlessCarryOver.Keys.Where(h => !Native.IsWindow(h)).ToList())
            {
                _borderlessCarryOver.Remove(hWnd);
            }
        }
    }
}