namespace MiniLauncher.Services
{
    /// <summary>
    /// Recognises the emergency gesture "hold Shift and type S, O, S" within a short window. It keeps only the
    /// position in the sequence and the time of the last step — it never stores or logs which keys were typed, so
    /// it is not a keylogger. The launcher feeds it key-down events (with whether Shift is held); it returns true
    /// on the step that completes S-O-S.
    /// </summary>
    public sealed class SosSequence
    {
        private const int S = 0x53, O = 0x4F; // virtual-key codes
        private readonly TimeSpan _window;

        private int _step;            // 0 = nothing yet, 1 = S seen, 2 = S,O seen
        private DateTime _lastStepAt;

        public SosSequence(TimeSpan? window = null) => _window = window ?? TimeSpan.FromSeconds(2);

        /// <summary>
        /// Feed one key-down. <paramref name="shiftDown"/> is whether a Shift key is held at that moment. Returns
        /// true exactly on the key-down that completes "Shift + S, O, S".
        /// </summary>
        public bool KeyDown(int vkey, bool shiftDown, DateTime now)
        {
            // The whole gesture requires Shift held; releasing it (so the next key arrives without Shift) drops
            // any progress.
            if (!shiftDown) { _step = 0; return false; }

            // Expired step resets, but the current key may still start a fresh sequence below.
            if (_step > 0 && now - _lastStepAt > _window) _step = 0;

            switch (_step)
            {
                case 0:
                    if (vkey == S) { _step = 1; _lastStepAt = now; }
                    break;
                case 1:
                    if (vkey == O) { _step = 2; _lastStepAt = now; }
                    else if (vkey == S) { _lastStepAt = now; }   // "S S …": stay waiting for O, keep latest S time
                    else _step = 0;                              // any other key breaks it
                    break;
                case 2:
                    if (vkey == S) { _step = 0; return true; }   // S, O, S complete
                    else if (vkey == O) { _lastStepAt = now; }   // "S O O …": still need the final S
                    else _step = 0;
                    break;
            }
            return false;
        }

        /// <summary>Forget any partial progress (e.g. when the game exits).</summary>
        public void Reset() => _step = 0;
    }
}
