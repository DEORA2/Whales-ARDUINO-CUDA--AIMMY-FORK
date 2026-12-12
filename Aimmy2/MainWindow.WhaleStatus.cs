using Whales2.AILogic;
using Whales2.UILibrary;
using Other;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Whales2
{
    /// <summary>
    /// Sidebar: the animated whale logo shows the same status as the aim card below it. The slow inputs (model, board,
    /// aim switch) come with the 500 ms status update. The aim state changes much faster (a lock can last 150 ms and
    /// goes stale after 250 ms), so while the whale shows aim assist on and Whales is focused, a light poll reads it
    /// and the aim key again.
    /// </summary>
    public partial class MainWindow
    {
        private DispatcherTimer? _whaleAimPoll;
        private bool _whaleHasModel, _whaleRunning, _whaleAimOn;

        private void UpdateWhaleStatus(bool hasModel, bool running, bool aimOn)
        {
            _whaleHasModel = hasModel;
            _whaleRunning = running;
            _whaleAimOn = aimOn;
            ShowWhaleStatus();
        }

        private void ShowWhaleStatus()
        {
            if (WhaleStatus == null) return;

            var aim = AimState.Read(Stopwatch.GetTimestamp());
            var state = WhaleStatusRules.Pick(_whaleHasModel, FileManager.CurrentlyLoadingModel, _whaleRunning, DeviceConnected,
                _whaleAimOn, IsAimingNow(_whaleRunning, _whaleAimOn), aim.State);

            string toolTip = state switch
            {
                WhaleState.NoModel => "No model loaded",
                WhaleState.Loading => "Loading the model…",
                WhaleState.LoadFailed => "The model didn't load",
                WhaleState.BoardMissing => "No mouse board connected: Whales can't move your mouse",
                WhaleState.Locked => "On target",
                WhaleState.Aiming => "Aiming",
                WhaleState.AimOn => "Aim assist is on",
                _ => "Ready"
            };
            WhaleStatus.SetState(state, aim.LockSerial, toolTip);
            UpdateWhaleAimPoll();
        }

        private void UpdateWhaleAimPoll()
        {
            if (_whaleAimPoll == null)
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WhaleStatusRules.AimPollMs) };
                timer.Tick += (_, _) => ShowWhaleStatus();
                Activated += (_, _) => UpdateWhaleAimPoll();
                Deactivated += (_, _) => UpdateWhaleAimPoll();
                StateChanged += (_, _) => UpdateWhaleAimPoll();
                Closed += (_, _) => timer.Stop();
                _whaleAimPoll = timer;
            }

            bool poll = WhaleStatus != null
                        && WhaleStatusRules.PollsAim(WhaleStatus.State, IsActive, WindowState == WindowState.Minimized);
            if (poll == _whaleAimPoll.IsEnabled) return;
            if (poll) _whaleAimPoll.Start();
            else _whaleAimPoll.Stop();
        }
    }
}
