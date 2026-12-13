using System.Diagnostics;
using System.Drawing;

namespace Whales2.AILogic
{
    /// <summary>What the aim is doing, for visuals (the FOV ring, the sidebar whale).</summary>
    public enum AimVisualState
    {
        /// <summary>Not aiming (aim assist off, aim key not held), or no recent news from the AI loop.</summary>
        Idle,
        /// <summary>Aiming, but nothing in the FOV.</summary>
        Searching,
        /// <summary>Aiming at a target; the crosshair isn't on it yet.</summary>
        Tracking,
        /// <summary>The crosshair has been on the target for a moment.</summary>
        Locked,
        /// <summary>Sticky aim is holding a target that is briefly out of sight.</summary>
        Held
    }

    /// <summary>
    /// Turns per-frame facts into an <see cref="AimVisualState"/>. Locked needs the crosshair on the target for
    /// <see cref="LockHoldSeconds"/>, and survives being off it (or the target briefly hidden) for up to
    /// <see cref="ReleaseSeconds"/>, so a wobble on the target doesn't flicker between Locked and Tracking.
    /// <see cref="LockSerial"/> goes up once each time a new lock starts.
    /// </summary>
    internal sealed class AimStateTracker
    {
        public const double LockHoldSeconds = 0.1;
        public const double ReleaseSeconds = 0.15;

        private double? _onTargetSince;
        private double _lastOnTarget;
        private bool _locked;

        public AimVisualState State { get; private set; } = AimVisualState.Idle;
        public long LockSerial { get; private set; }

        /// <param name="engaged">Aim assist is on and allowed to move the mouse right now.</param>
        /// <param name="hasTarget">A target was chosen this frame (real or held by sticky aim).</param>
        /// <param name="held">The target is sticky aim's stand-in for one that is briefly out of sight.</param>
        /// <param name="onTarget">The crosshair is inside the target's box.</param>
        public AimVisualState Update(bool engaged, bool hasTarget, bool held, bool onTarget, double nowSeconds)
        {
            if (!engaged || !hasTarget)
            {
                _onTargetSince = null;
                _locked = false;
                return State = engaged ? AimVisualState.Searching : AimVisualState.Idle;
            }

            if (held)
            {
                _onTargetSince = null;
                if (_locked && nowSeconds - _lastOnTarget > ReleaseSeconds) _locked = false;
                return State = _locked ? AimVisualState.Locked : AimVisualState.Held;
            }

            if (onTarget)
            {
                _lastOnTarget = nowSeconds;
                _onTargetSince ??= nowSeconds;
                if (!_locked && nowSeconds - _onTargetSince.Value >= LockHoldSeconds)
                {
                    _locked = true;
                    LockSerial++;
                }
            }
            else
            {
                _onTargetSince = null;
                if (_locked && nowSeconds - _lastOnTarget > ReleaseSeconds) _locked = false;
            }

            return State = _locked ? AimVisualState.Locked : AimVisualState.Tracking;
        }

        /// <summary>The crosshair (centre of the capture, in capture pixels) is inside the box. Edges count as inside.</summary>
        public static bool IsOnTarget(RectangleF box, float crossX, float crossY) =>
            crossX >= box.Left && crossX <= box.Right && crossY >= box.Top && crossY <= box.Bottom;
    }

    /// <summary>
    /// The latest aim state, written by the AI thread and read by the UI without locks. A state older than
    /// <see cref="StaleSeconds"/> reads as Idle, so a stopped or stalled AI loop never leaves a ring "locked".
    /// </summary>
    internal static class AimState
    {
        public const double StaleSeconds = 0.25;

        private static int _state;
        private static long _lockSerial;
        private static long _stamp;

        /// <summary>Called by the AI thread.</summary>
        public static void Publish(AimVisualState state, long lockSerial, long nowTicks)
        {
            Volatile.Write(ref _lockSerial, lockSerial);
            Volatile.Write(ref _state, (int)state);
            Volatile.Write(ref _stamp, nowTicks);
        }

        /// <summary>Keeps the last state fresh without changing it (the screen didn't change, so neither did the aim).</summary>
        public static void Touch(long nowTicks) => Volatile.Write(ref _stamp, nowTicks);

        public static (AimVisualState State, long LockSerial) Read(long nowTicks)
        {
            long stamp = Volatile.Read(ref _stamp);
            var state = (AimVisualState)Volatile.Read(ref _state);
            long serial = Volatile.Read(ref _lockSerial);
            bool stale = stamp == 0 || (nowTicks - stamp) / (double)Stopwatch.Frequency > StaleSeconds;
            return (stale ? AimVisualState.Idle : state, serial);
        }
    }
}
