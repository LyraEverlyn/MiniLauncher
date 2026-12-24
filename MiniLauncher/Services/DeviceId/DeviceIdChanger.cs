using System.IO;
using System.Text.Json;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Changes the saved device ID, always saving the one it replaces first, and only while the game is closed.
    /// Methods throw <see cref="InvalidOperationException"/> when a change is not possible now, and an I/O or access
    /// exception when it failed; either way the saved ID is as it was.
    /// </summary>
    /// <param name="historyPath">Where the replaced IDs are kept, the latest last.</param>
    public sealed class DeviceIdChanger(DeviceIdStore store, string historyPath, Func<bool> gameIsRunning, LogSink log)
    {
        public static DeviceIdChanger ForGame(LogSink log) => new(DeviceIdStore.ForGame(),
            AppPaths.InData("device_id_history.json"), () => GameInstall.RunningProcessNames().Count > 0, log);

        /// <summary>The ID the official launcher would use now; null when it would make one from the hardware.</summary>
        public string? Current => IdOf(store.Read());

        public bool CanRestore => ReadHistory().Count > 0;

        /// <summary>Sets a new random ID.</summary>
        public void Refresh()
        {
            string id = DeviceIdFormat.NewRandom();
            Replace(new(id, DeviceIdFormat.EncodeProfile(id)), "refreshed");
        }

        /// <summary>Removes the saved ID, so the official launcher makes the hardware one again when it next runs.</summary>
        public void ResetToHardware() => Replace(new(null, null), "reset to the hardware one");

        /// <summary>Goes back to the ID before the latest change. Can be repeated to go back further.</summary>
        public void Restore()
        {
            RequireGameClosed();
            var history = ReadHistory();
            if (history.Count == 0) throw new InvalidOperationException("There is no earlier device ID.");
            Apply(history[^1], history, history[..^1], "restored", store.Read());
        }

        private void Replace(DeviceIdState next, string what)
        {
            RequireGameClosed();
            var before = store.Read();
            if (before == next) return;
            var history = ReadHistory();
            Apply(next, history, [.. history, before], what, before);
        }

        // The history goes first: if it cannot be written, nothing has been changed yet.
        private void Apply(DeviceIdState next, List<DeviceIdState> history, List<DeviceIdState> newHistory,
            string what, DeviceIdState before)
        {
            WriteHistory(newHistory);
            try { store.Write(next); }
            catch
            {
                WriteHistory(history);
                throw;
            }
            log.Info($"Device ID {what}: {DeviceIdFormat.Short(IdOf(before))} -> {DeviceIdFormat.Short(IdOf(next))}");
        }

        private void RequireGameClosed()
        {
            if (gameIsRunning()) throw new InvalidOperationException("The game is running.");
        }

        private static string? IdOf(DeviceIdState state) =>
            state.Registry ?? (state.Profile == null ? null : DeviceIdFormat.DecodeProfile(state.Profile));

        // An unreadable history throws rather than counting as empty, which would overwrite the IDs in it.
        private List<DeviceIdState> ReadHistory()
        {
            if (!File.Exists(historyPath)) return [];
            try { return JsonSerializer.Deserialize<List<DeviceIdState>>(File.ReadAllText(historyPath)) ?? []; }
            catch (JsonException ex) { throw new IOException($"{historyPath} is damaged.", ex); }
        }

        private void WriteHistory(List<DeviceIdState> history)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
            string temp = historyPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(history));
            File.Move(temp, historyPath, overwrite: true);
        }
    }
}
