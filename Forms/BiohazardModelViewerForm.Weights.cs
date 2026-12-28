#nullable enable
using System.Text.Json;
namespace Tool_Hazard.Forms;

public sealed partial class BiohazardModelViewerForm
{
    private void PopulateWeights(ToolStripMenuItem menu)
    {
        while(menu.DropDownItems.Count>0) menu.DropDownItems[0].Dispose();
        var model=_survivor;
        menu.Enabled=model!=null;
        if(model==null) return;
        void View(int bone) { model.WeightBone=bone; LoadSurvivorMesh(); }
        menu.DropDownItems.Add("Normal view",null,(_,_)=>View(-1));
        var bones=new ToolStripMenuItem(model.HasSkin ? "Weight heatmap" : "Rigid bone assignments");
        menu.DropDownItems.Add(bones);
        for(int i=0;i<model.WeightCount;i++){
            int bone=i;
            bones.DropDownItems.Add(new ToolStripMenuItem($"Bone {i:D2}",null,(_,_)=>View(bone)){Checked=model.WeightBone==i});
        }
        if(!model.HasSkin) return;
        void Edit(bool import){
            using FileDialog d=import ? new OpenFileDialog() : new SaveFileDialog();
            d.Filter="Editable weights|*.json|Survivor skin|*.SKIN";
            d.FileName=Path.GetFileNameWithoutExtension(_path);
            if(d.ShowDialog(this)!=DialogResult.OK) return;
            try {
                if(import){ model.ImportWeights(d.FileName); View(0); }
                else model.ExportWeights(d.FileName);
            } catch(Exception ex){MessageBox.Show(this,ex.Message,"NAB weights");}
        }
        menu.DropDownItems.Add("Export weights...",null,(_,_)=>Edit(false));
        menu.DropDownItems.Add("Import weights...",null,(_,_)=>Edit(true));
    }

    private sealed partial class SurvivorNab
    {
        private byte[]? _skin;
        public int WeightBone=-1;
        public bool HasSkin=>_skin!=null;
        public int WeightCount=>HasSkin?16:NodeCount;
        private record Row(int[] Bones,float[] Weights);
        private record WeightFile(uint VertexCrc,Row[] Vertices);
        private uint VertexCrc(){
            uint c=uint.MaxValue;
            foreach(byte b in _data.AsSpan(8,_vertices.Length*36)){
                c^=b;
                for(int bit=0;bit<8;bit++) c=(c>>1)^((c&1)!=0?0xedb88320u:0);
            }
            return ~c;
        }
        public void ReadWeights(string path){
            string file=Path.ChangeExtension(path,".SKIN");
            if(!File.Exists(file)) return;
            var bytes=File.ReadAllBytes(file);
            CheckWeights(bytes);
            _skin=bytes;
        }
        private void CheckWeights(byte[] data){
            if(data.Length!=12+32L*_vertices.Length || !data.AsSpan(0,4).SequenceEqual("SKN1"u8) ||
                BitConverter.ToInt32(data,4)!=_vertices.Length || BitConverter.ToUInt32(data,8)!=VertexCrc())
                throw new InvalidDataException("Skin and NAB vertex streams do not match. Use the original vertex order.");
            for(int offset=12;offset<data.Length;offset+=32){
                for(int i=0;i<3;i++)
                    if(!(Math.Abs(BitConverter.ToSingle(data,offset+4*i))<10000)) throw new InvalidDataException("Invalid bind position.");
                float sum=0; bool ended=false;
                for(int i=0;i<4;i++){
                    float w=BitConverter.ToSingle(data,offset+16+i*4);
                    if(data[offset+12+i]>=16 || !(w>=0 && w<=1) || ended && w>0)
                        throw new InvalidDataException("Use bones 0–15 and place zero weights last.");
                    ended=w==0; sum+=w;
                }
                if(Math.Abs(sum-1)>.0001f) throw new InvalidDataException("Weights must sum to one.");
            }
        }
        private Color Heat(int vertex,SurvivorGroup group){
            float w=0;
            if(_skin==null) w=group.NodeIndex==WeightBone?1:0;
            else for(int i=0;i<4;i++){
                int o=12+32*vertex;
                if(_skin[o+12+i]==WeightBone) w+=BitConverter.ToSingle(_skin,o+16+i*4);
            }
            w=Math.Clamp(w,0,1);
            return Color.FromArgb((int)(255*w),(int)(240*(1-Math.Abs(2*w-1))),(int)(255*(1-w)));
        }
        public void ExportWeights(string path){
            if(_skin==null) throw new InvalidDataException("No SKIN loaded.");
            CheckWeights(_skin);
            if(Path.GetExtension(path).Equals(".skin",StringComparison.OrdinalIgnoreCase)){
                File.WriteAllBytes(path,_skin); return;
            }
            var rows=new Row[_vertices.Length];
            for(int i=0;i<rows.Length;i++){
                int o=12+32*i;
                rows[i]=new Row(_skin[(o+12)..(o+16)].Select(x=>(int)x).ToArray(),Enumerable.Range(0,4).Select(k=>BitConverter.ToSingle(_skin,o+16+k*4)).ToArray());
            }
            File.WriteAllText(path,JsonSerializer.Serialize(new WeightFile(VertexCrc(),rows)));
        }
        public void ImportWeights(string path){
            if(_skin==null) throw new InvalidDataException("No bind positions.");
            if(Path.GetExtension(path).Equals(".skin",StringComparison.OrdinalIgnoreCase)){ReadWeights(path);return;}
            var doc=JsonSerializer.Deserialize<WeightFile>(File.ReadAllText(path));
            if(doc?.VertexCrc!=VertexCrc() || doc.Vertices.Length!=_vertices.Length) throw new InvalidDataException("Different mesh.");
            byte[] next=(byte[])_skin.Clone();
            for(int i=0;i<doc.Vertices.Length;i++){
                var row=doc.Vertices[i];
                if(row.Bones.Length!=4 || row.Weights.Length!=4) throw new InvalidDataException("Four influences required.");
                for(int k=0;k<4;k++) next[24+i*32+k]=checked((byte)row.Bones[k]);
                Buffer.BlockCopy(row.Weights,0,next,28+i*32,16);
            }
            CheckWeights(next);
            _skin=next;
        }
    }
}
