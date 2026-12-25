#nullable enable
using System.Drawing.Imaging;
using System.Text;

namespace Tool_Hazard.Forms;

public sealed partial class BiohazardModelViewerForm
{
    private void PopulateMaterialMenu(ToolStripMenuItem menu)
    {
        while (menu.DropDownItems.Count > 0) menu.DropDownItems[0].Dispose();
        var model = _survivor;
        menu.Enabled = false;
        if (model == null || model.Materials() is not { } maps) return;
        menu.Enabled = true;
        foreach (var (key, label) in new[] { ("BASE","Color"), ("NORM","Normal"), ("ROUG","Roughness") })
        {
            var item = new ToolStripMenuItem(label);
            menu.DropDownItems.Add(item);
            item.DropDownItems.Add("View...", null, (_, _) => Run(() =>
            {
                using var image = maps.Read(key);
                ShowTexturePreview(label, image, $"Embedded {label} map — {image.Width} × {image.Height}");
            }));
            item.DropDownItems.Add("Export PNG...", null, (_, _) => Run(() =>
            {
                using var dialog = new SaveFileDialog { Filter = "PNG|*.png", FileName = $"{Path.GetFileNameWithoutExtension(_path)}_{label}.png" };
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    File.WriteAllBytes(dialog.FileName, maps.Chunks[key]);
            }));
            item.DropDownItems.Add("Replace PNG...", null, (_, _) => Run(() =>
            {
                using var dialog = new OpenFileDialog { Filter = "PNG|*.png" };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                using var image = new Bitmap(dialog.FileName);
                model.ReplaceMap(maps, key, image);
                LoadSurvivorMesh();
            }));
        }

        void Run(Action action)
        {
            try { action(); }
            catch (Exception e) { MessageBox.Show(this, e.Message, "NAB material maps", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
    }

    // ARK1 resides below the sampled rows of the single native A1R5G5B5 surface.
    // Regular multi-page NABs use a separate, unrelated page table.
    private sealed record MaterialSet(int Offset, int End, Dictionary<string, byte[]> Chunks)
    {
        public Bitmap Read(string key)
        {
            using var stream = new MemoryStream(Chunks[key]);
            using var image = new Bitmap(stream);
            return new Bitmap(image);
        }
    }

    private sealed partial class SurvivorNab
    {
        public MaterialSet? Materials()
        {
            if (Texture.SurfaceCount != 1) return null;
            int start = Texture.FirstSurfaceOffset, pitch = Texture.Width * 2;
            int end = start + Texture.Height * pitch;
            for (int pos = start + 5 * pitch; pos <= end - 4; pos += pitch)
            {
                if (!_data.AsSpan(pos, 4).SequenceEqual("ARK1"u8)) continue;
                int cursor = pos + 4;
                var chunks = new Dictionary<string, byte[]>();
                foreach (string tag in new[] { "BASE", "NORM", "ROUG", "EDD0", "EMR0" })
                {
                    if (end - cursor < 8 || Encoding.ASCII.GetString(_data, cursor, 4) != tag) break;
                    int n = BitConverter.ToInt32(_data, cursor + 4);
                    cursor += 8;
                    if (n < 0 || n > end - cursor) break;
                    var data = _data.AsSpan(cursor, n);
                    if (chunks.Count < 3 && (n < 24 || data[0] != 137 || !data.Slice(1,7).SequenceEqual("PNG\r\n\x1a\n"u8)
                        || System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[16..]) != (pos-start)/pitch-4
                        || System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[20..]) != (pos-start)/pitch-4
                        || (pos-start)/pitch-4 > Texture.Width)) break;
                    chunks.Add(tag, data.ToArray());
                    cursor += n;
                }
                if (chunks.Count != 5) continue;
                if (end - cursor >= 8 && _data.AsSpan(cursor, 4).SequenceEqual("PL08"u8))
                {
                    int size = BitConverter.ToInt32(_data, cursor + 4);
                    if (size < 0 || size > end - cursor - 8)
                        throw new InvalidDataException("Truncated Carlos motion bank.");
                    chunks.Add("PL08", _data.AsSpan(cursor + 8, size).ToArray());
                    cursor += 8 + size;
                }
                return new MaterialSet(pos, cursor, chunks);
            }
            return null;
        }

        public void ReplaceMap(MaterialSet maps, string key, Bitmap image)
        {
            if (key is not ("BASE" or "NORM" or "ROUG")) throw new ArgumentException(nameof(key));
            using var old = maps.Read(key);
            if (image.Size != old.Size)
                throw new InvalidDataException($"Use a {old.Width} × {old.Height} PNG to preserve the UV layout.");
            using var png = new MemoryStream();
            image.Save(png, ImageFormat.Png);
            using var payload = new MemoryStream();
            using var writer = new BinaryWriter(payload);
            writer.Write("ARK1"u8);
            foreach (var (tag, original) in maps.Chunks)
            {
                byte[] bytes = tag == key ? png.ToArray() : original;
                writer.Write(Encoding.ASCII.GetBytes(tag));
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            int start = Texture.FirstSurfaceOffset;
            if (payload.Length > start + Texture.Width * Texture.Height * 2 - maps.Offset)
                throw new InvalidDataException("The replacement exceeds the available NAB material space.");
            byte[] next = (byte[])_data.Clone();
            Array.Clear(next, maps.Offset, maps.End - maps.Offset);
            payload.ToArray().CopyTo(next, maps.Offset);
            if (key == "BASE")
            {
                byte[] pixels = EncodeSurface(image);
                for (int y = 0; y < image.Height; y++)
                    Buffer.BlockCopy(pixels, y * image.Width * 2, next, start + y * Texture.Width * 2, image.Width * 2);
            }
            Texture = new SurvivorTexture(next, new[] { (start, Texture.Width, Texture.Height) });
            _data = next;
            CommitTextureEdits();
        }
    }
}
