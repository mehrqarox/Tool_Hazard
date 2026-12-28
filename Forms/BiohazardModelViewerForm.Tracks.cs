#nullable enable
using System.Text.Json;

namespace Tool_Hazard.Forms;

public sealed partial class BiohazardModelViewerForm
{
    private void PopulateTracks(ContextMenuStrip menu)
    {
        while (menu.Items.Count > 0) menu.Items[0].Dispose();

        var model = _survivor;
        int selector = _animation.SelectedIndex;
        if (model == null || selector < 0 || !model.HasAnyTrack(selector)) return;

        void Track(string label, int entry, int pair)
        {
            if (!model.HasTrack(entry, pair, selector)) return;

            var item = new ToolStripMenuItem(label);
            menu.Items.Add(item);
            void Edit(bool import)
            {
                try
                {
                    using FileDialog dialog = import ? new OpenFileDialog() : new SaveFileDialog();
                    dialog.Filter = "Motion frames and event codes|*.json";
                    dialog.FileName = $"Ark-{entry:D2}-{pair}-{selector:D2}";
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    if (import) model.ImportTrack(entry, pair, selector, dialog.FileName);
                    else model.ExportTrack(entry, pair, selector, dialog.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Ark motion");
                }
            }

            item.DropDownItems.Add("Export frames...", null, (_, _) => Edit(false));
            item.DropDownItems.Add("Import frames...", null, (_, _) => Edit(true));
        }

        foreach (int slot in new[] { 2, 3, 4, 5, 6, 7 })
            Track($"PL08W{slot:X2} reload" + (slot == 4 ? " / launcher fallback" : ""), slot + 1, 5);
        Track("Launcher", 0, 5);
        Track("Zombie grab", 0, 2);
    }

    private sealed partial class SurvivorNab
    {
        private record Key(int Frame, int Event);
        private record Track(int Entry, int Pair, int Clip, Key[] Frames);
        private static readonly (int Entry, int Pair)[] MotionTrackGroups =
        {
            (3, 5), (4, 5), (5, 5), (6, 5), (7, 5), (8, 5), (0, 5), (0, 2)
        };

        public int[] AvailableTrackClips()
        {
            var maps = Materials();
            if (maps == null || !maps.Chunks.ContainsKey("PL08")) return Array.Empty<int>();
            var clips = new List<int>();
            for (int clip = 0; clip < 256; clip++)
                if (MotionTrackGroups.Any(group => FindTrack(maps, group.Entry, group.Pair, clip).Count > 0))
                    clips.Add(clip);
            return clips.ToArray();
        }

        public bool HasAnyTrack(int clip)
        {
            var maps = Materials();
            return maps != null && maps.Chunks.ContainsKey("PL08") &&
                MotionTrackGroups.Any(group => FindTrack(maps, group.Entry, group.Pair, clip).Count > 0);
        }

        private (int Offset, int Count, int Max) FindTrack(int entry, int pair, int clip)
        {
            var maps = Materials();
            return maps == null ? default : FindTrack(maps, entry, pair, clip);
        }

        private static (int Offset, int Count, int Max) FindTrack(MaterialSet maps, int entry, int pair, int clip)
        {
            if (!maps.Chunks.TryGetValue("PL08", out var bank)) return default;
            int directoryEntry = entry * 28 + pair * 4;
            if (directoryEntry < 0 || directoryEntry > bank.Length - 8 || clip < 0) return default;

            int entryDirectory = BitConverter.ToInt32(bank, directoryEntry);
            int entryEnd = BitConverter.ToInt32(bank, directoryEntry + 4);
            if (entryDirectory < 616 || entryDirectory > bank.Length - 8 ||
                entryEnd <= entryDirectory || entryEnd > bank.Length - 8)
                return default;

            int directorySize = BitConverter.ToUInt16(bank, entryDirectory + 2);
            if (directorySize < 8 || directorySize % 8 != 0 || clip >= directorySize / 8) return default;

            int descriptor = entryDirectory + 8 * clip;
            if (descriptor > entryEnd - 8) return default;

            int count = BitConverter.ToUInt16(bank, descriptor);
            int dataOffset = entryDirectory + BitConverter.ToUInt16(bank, descriptor + 2);
            if (dataOffset < entryDirectory + directorySize || (long)dataOffset + count * 2 > entryEnd)
                return default;

            int stride = BitConverter.ToUInt16(bank, entryEnd + 6);
            if (stride != (pair == 5 ? 52 : 76)) return default;

            int end = bank.Length;
            for (int i = 0; i < 616; i += 4)
            {
                int next = BitConverter.ToInt32(bank, i);
                if (next > entryEnd && next < end) end = next;
            }

            int frameBase = BitConverter.ToUInt16(bank, entryEnd + 2);
            int frameOffset = BitConverter.ToUInt16(bank, descriptor + 4);
            long maximum = ((long)end - entryEnd - frameBase) / stride - 1 - frameOffset;
            if (maximum < 0) return default;

            return (maps.End - bank.Length + dataOffset, count, (int)Math.Min(maximum, 255));
        }

        public bool HasTrack(int entry, int pair, int clip) => FindTrack(entry, pair, clip).Count > 0;

        public void ExportTrack(int entry, int pair, int clip, string path)
        {
            var (offset, count, _) = FindTrack(entry, pair, clip);
            if (count == 0) throw new InvalidDataException("Missing track.");
            var keys = Enumerable.Range(0, count)
                .Select(i => new Key(_data[offset + i * 2], _data[offset + i * 2 + 1]))
                .ToArray();
            File.WriteAllText(path, JsonSerializer.Serialize(
                new Track(entry, pair, clip, keys), new JsonSerializerOptions { WriteIndented = true }));
        }

        public void ImportTrack(int entry, int pair, int clip, string path)
        {
            var (offset, count, max) = FindTrack(entry, pair, clip);
            var track = JsonSerializer.Deserialize<Track>(File.ReadAllText(path));
            if (count == 0 || track == null || track.Entry != entry || track.Pair != pair || track.Clip != clip ||
                track.Frames == null || track.Frames.Length != count ||
                track.Frames.Any(frame => frame == null || frame.Frame < 0 || frame.Frame > max || frame.Event < 0 || frame.Event > 255))
                throw new InvalidDataException($"Expected this track with {count} frames, indices 0–{max} and event bytes 0–255.");

            foreach (var key in track.Frames)
            {
                _data[offset++] = (byte)key.Frame;
                _data[offset++] = (byte)key.Event;
            }
        }
    }
}
