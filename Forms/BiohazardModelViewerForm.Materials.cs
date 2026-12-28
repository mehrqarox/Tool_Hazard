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
        menu.Visible = false;
        menu.Enabled = false;
        if (model?.Materials() is not { } maps) return;
        menu.Visible = true;
        menu.Enabled = true;
        foreach (var (key, label) in new[] { ("BASE","Color"), ("NORM","Normal"), ("ROUG","Roughness"), ("METL","Metallic") })
        {
            if(!maps.Chunks.ContainsKey(key)) continue;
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
        private Dictionary<string,byte[]> _packed=new();
        public bool IsPacked=>_packed.Count>0;
        private static Dictionary<string,byte[]> SplitPacked(ref byte[] data){
            var result=new Dictionary<string,byte[]>();
            if(data.Length<8 || !data.AsSpan(data.Length-4).SequenceEqual("BTM1"u8)) return result;
            int end=data.Length-8, start=BitConverter.ToInt32(data,end);
            if(data.Length>67108864 || start<16 || start>=end) throw new InvalidDataException("Invalid BTM1 footer.");
            for(int pos=start;pos<end;){
                if(end-pos<8 || result.Count>=16) throw new InvalidDataException("Invalid BTM1 header.");
                string tag=Encoding.ASCII.GetString(data,pos,4);
                int length=BitConverter.ToInt32(data,pos+4);
                pos+=8;
                if(length<=0 || length>end-pos || !result.TryAdd(tag,data.AsSpan(pos,length).ToArray()))
                    throw new InvalidDataException("Invalid BTM1 chunk.");
                pos+=length;
            }
            Array.Resize(ref data,start);
            return result;
        }

        public MaterialSet? Materials() => _packed.ContainsKey("BASE") ? new(-1,-1,_packed) : null;

        public void ImportLegacyMaps()
        {
            if (ReadLegacyMaps() is not { } legacy) return;
            foreach (var pair in legacy.Chunks)
                if (pair.Value.Length > 0) _packed.TryAdd(pair.Key, pair.Value);
            Array.Clear(_data, legacy.Offset, legacy.End - legacy.Offset);
            CommitTextureEdits();
        }

        public void ApplyPackedColor(bool commit = false)
        {
            if (Texture.SurfaceCount != 1 || Materials() is not { } maps) return;
            using var color = maps.Read("BASE");
            // Ark uses only the upper-left portion of the native surface.
            if (color.Width > Texture.Width || color.Height > Texture.Height) return;
            byte[] target = commit ? _data : (byte[])_data.Clone();
            var bits = color.LockBits(new Rectangle(Point.Empty, color.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                var pixels = new int[color.Width];
                var row = new short[color.Width];
                for (int y = 0; y < color.Height; y++) {
                    System.Runtime.InteropServices.Marshal.Copy(bits.Scan0 + y * bits.Stride, pixels, 0, pixels.Length);
                    for (int x = 0; x < row.Length; x++) {
                        int c = pixels[x];
                        row[x] = unchecked((short)(0x8000 | ((c >> 9) & 0x7c00) | ((c >> 6) & 0x3e0) | ((c >> 3) & 31)));
                    }
                    Buffer.BlockCopy(row, 0, target, Texture.FirstSurfaceOffset + y * Texture.Width * 2, row.Length * 2);
                }
            } finally { color.UnlockBits(bits); }
            Texture = new SurvivorTexture(target, new[] { (Texture.FirstSurfaceOffset, Texture.Width, Texture.Height) });
            if (commit) CommitTextureEdits();
        }

        private MaterialSet? ReadLegacyMaps()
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
            if (key is not ("BASE" or "NORM" or "ROUG" or "METL")) throw new ArgumentException(nameof(key));
            using var old = maps.Read(key);
            if (image.Size != old.Size)
                throw new InvalidDataException($"Use a {old.Width} × {old.Height} PNG to preserve the UV layout.");
            using var png = new MemoryStream();
            image.Save(png, ImageFormat.Png);
            _packed[key] = png.ToArray();
            if (key == "BASE") ApplyPackedColor(commit: true);
        }
    }
}
