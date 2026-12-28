using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Small persisted on/off flags for the opt-in lockdown switches, so a choice survives relaunch and can be
    /// applied to the game BEFORE it starts (the tray, which also toggles them, only exists after launch — too
    /// late to stop a channel the game opened immediately). Backed by marker files so there is no parsing to go
    /// wrong; absent file = off.
    /// </summary>
    public static class LockdownSettings
    {
        private static string Flag(string name) => AppPaths.InData(name);

        private static bool Get(string name)
        {
            try { return File.Exists(Flag(name)); } catch { return false; }
        }

        private static void Set(string name, bool on)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Data);
                if (on) File.WriteAllText(Flag(name), "1");
                else if (File.Exists(Flag(name))) File.Delete(Flag(name));
            }
            catch { /* best-effort; a lost setting just defaults to off */ }
        }

        /// <summary>Whether the team-invite / friend push channel should be refused.</summary>
        public static bool InviteBlockOn
        {
            get => Get("invite_block.on");
            set => Set("invite_block.on", value);
        }

        /// <summary>
        /// Whether text from other players is stopped from running as code inside the game. Off unless turned on:
        /// it changes the game's memory, which could get an account banned.
        /// </summary>
        public static bool LoadGuardOn
        {
            get => Get("load_guard.on");
            set => Set("load_guard.on", value);
        }

        /// <summary>
        /// Which messages from other players are filtered inside the game. All off unless turned on: like
        /// <see cref="LoadGuardOn"/> they change the game's memory, which could get an account banned.
        /// </summary>
        public static RoomFilters RoomFilters
        {
            get => (Get("room_commands.on") ? RoomFilters.Commands : 0) | (Get("room_kicks.on") ? RoomFilters.Kicks : 0) |
                (Get("room_spam.on") ? RoomFilters.Spam : 0) |
                (Get("room_commands.on") && Get("room_autokick.on") ? RoomFilters.AutoKick : 0);
            set
            {
                Set("room_commands.on", value.HasFlag(RoomFilters.Commands));
                Set("room_kicks.on", value.HasFlag(RoomFilters.Kicks));
                Set("room_spam.on", value.HasFlag(RoomFilters.Spam));
                Set("room_autokick.on", value.HasFlag(RoomFilters.Commands | RoomFilters.AutoKick));
            }
        }

        /// <summary>The choices for <see cref="RoomKickAfter"/>.</summary>
        public static readonly int[] RoomKickChoices = [10, 20, 50, 100];

        /// <summary>How many refused commands within ten seconds get a player kicked. Anything unreadable means 20.</summary>
        public static int RoomKickAfter
        {
            get
            {
                try
                {
                    return int.TryParse(File.ReadAllText(Flag("room_autokick_after")), out int after) &&
                        RoomKickChoices.Contains(after) ? after : 20;
                }
                catch { return 20; }
            }
            set
            {
                try
                {
                    Directory.CreateDirectory(AppPaths.Data);
                    File.WriteAllText(Flag("room_autokick_after"), value.ToString());
                }
                catch { /* best-effort, as above */ }
            }
        }

        /// <summary>
        /// Whether the code guard lets the game's own fix in start_announcement.lua run. On unless the marker file
        /// is there; it has no switch in the window.
        /// </summary>
        public static bool GameFixOn => !Get("game_fix.off");

        /// <summary>
        /// Whether the game may read only the Mini World folders. Off unless turned on, until it has proven itself in
        /// the real game.
        /// </summary>
        public static bool ReadFenceOn
        {
            get => Get("read_fence.on");
            set => Set("read_fence.on", value);
        }

        /// <summary>
        /// Whether the friend list still loads while the invite channel is refused. On unless turned off.
        /// </summary>
        public static bool FriendListOn
        {
            get => !Get("friend_list.off");
            set => Set("friend_list.off", !value);
        }

        /// <summary>
        /// Whether the game may reach only the official servers. On unless the player turned it off, so the marker
        /// file records "off".
        /// </summary>
        public static bool OfficialOnlyOn
        {
            get => !Get("official_only.off");
            set => Set("official_only.off", !value);
        }
    }
}
