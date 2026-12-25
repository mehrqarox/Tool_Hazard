using System.Numerics;
using System.Runtime.InteropServices;
using System.Drawing.Drawing2D;
using Tool_Hazard.Biohazard.Model;

namespace Tool_Hazard.Forms;

public sealed partial class BiohazardModelViewerForm
{
    private void CommitPart(int index, Vector3[] points, Matrix4x4 rotation)
    {
        if (_survivor != null)
        {
            _survivor.EditPart(index, points, rotation);
            return;
        }
        static short Quantize(float v) => checked((short)MathF.Round(v));
        for (int i = 0; i < points.Length; i++)
            points[i] = new(Quantize(points[i].X), Quantize(points[i].Y), Quantize(points[i].Z));
        if (_survivorHmd != null)
        {
            _survivorHmd.EditPart(index, points);
            return;
        }
        var mesh = _model!.GetMesh(_mesh.SelectedIndex);
        var data = mesh.Data.ToArray();
        (int start, int count, int normals, int normalCount) = mesh switch
        {
            Tmd t => (12+t.Objects[index].vtx_offset, (int)t.Objects[index].vtx_count,
                12+t.Objects[index].nor_offset, (int)t.Objects[index].nor_count),
            Md1 m => (12+m.Objects[index*2].vtx_offset, m.Objects[index*2].vtx_count,
                12+m.Objects[index*2].nor_offset, m.Objects[index*2].nor_count),
            Md2 m => (8+m.Objects[index].vtx_offset, (int)m.Objects[index].vtx_count,
                8+m.Objects[index].nor_offset, (int)m.Objects[index].vtx_count),
            _ => throw new InvalidDataException("Unsupported mesh format.")
        };
        if (points.Length != count) throw new InvalidDataException("Vertex layout differs from the native part.");
        void Write(int offset, Vector3 p)
        {
            var xyz = MemoryMarshal.Cast<byte,short>(data.AsSpan(offset,6));
            xyz[0] = Quantize(p.X);
            xyz[1] = Quantize(p.Y);
            xyz[2] = Quantize(p.Z);
        }
        for (int i = 0; i < count; i++) Write(start+i*8, points[i]);
        if (!rotation.IsIdentity)
            for (int i = 0; i < normalCount; i++)
            {
                int offset = normals+i*8;
                var xyz = MemoryMarshal.Cast<byte,short>(data.AsSpan(offset,6));
                Write(offset, Vector3.TransformNormal(new Vector3(xyz[0],xyz[1],xyz[2]),rotation));
            }
        _model.SetMesh(_mesh.SelectedIndex, mesh switch
        {
            Tmd => new Tmd(data), Md1 => new Md1(data), _ => new Md2(data)
        });
    }

    private sealed partial class SurvivorHmd
    {
        public void EditPart(int index, Vector3[] points)
        {
            var parts = DecodeMeshParts();
            var part = parts[index];
            if (points.Length != part.RenderPart.LocalVertices.Length ||
                parts.Count(p => p.VertexTop == part.VertexTop) > 1)
                throw new InvalidDataException("Cannot independently edit a shared HMD vertex block.");
            for (int i = 0; i < points.Length; i++)
                WriteVertex(part.VertexTop,i,points[i].X,points[i].Y,points[i].Z,"Viewport edit");
        }
    }

    private sealed partial class SurvivorNab
    {
        public void EditPart(int index, Vector3[] points, Matrix4x4 rotation)
        {
            var group = _groups[index];
            int first = group.TriangleStart*3;
            if (points.Length != group.TriangleCount*3) throw new InvalidDataException("Group size changed.");
            var old = _vertices.AsSpan(first,points.Length).ToArray();
            var normals = _normals.AsSpan(first,points.Length).ToArray();
            try
            {
                points.CopyTo(_vertices,first);
                if (!rotation.IsIdentity)
                    for (int i = 0; i < normals.Length; i++)
                        _normals[first+i] = Vector3.TransformNormal(normals[i],rotation);
                _data = SerializeMesh();
            }
            catch
            {
                old.CopyTo(_vertices,first);
                normals.CopyTo(_normals,first);
                throw;
            }
        }
    }

    private sealed partial class ModelViewport
    {
        private enum Tool { Orbit, Move, Rotate, Scale, Transform }
        private Tool _tool, _handle;
        private readonly ToolTip _toolTips = new();
        private readonly List<Button> _buttons = new();
        public Func<bool>? CanEdit;
        public Action? Pause;
        public Action<int,Vector3[],Matrix4x4>? Commit;
        private Vector3[]? _before;
        private Matrix4x4 _pose, _inverse, _turn;
        private Vector3 _pivot;
        private PointF _origin;
        private int _axis;
        private float Pixels => Math.Min(Width,Height)*0.42f/_radius*_zoom;
        private Matrix4x4 Camera => Matrix4x4.CreateRotationY(_yaw)*Matrix4x4.CreateRotationX(_pitch);
        private RenderPart? Active => (uint)_selectedPart < _parts.Count &&
            _parts[_selectedPart].Visible && _parts[_selectedPart].Vertices.Length > 0 ? _parts[_selectedPart] : null;

        private void AddTools()
        {
            foreach (var tool in new[]{Tool.Move,Tool.Rotate,Tool.Scale,Tool.Transform})
            {
                var button = new Button { AccessibleName = tool.ToString(), TabStop = false,
                    FlatStyle = FlatStyle.Flat, Size = new Size(36,36), Location = new Point(9,9+37*_buttons.Count),
                    Visible = false, Cursor = Cursors.Hand };
                button.FlatAppearance.BorderSize = 0;
                button.Paint += (_,e) =>
                {
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(_tool == tool ? Color.FromArgb(58,110,175) : button.ClientRectangle.Contains(button.PointToClient(MousePosition)) ? Color.DimGray : Color.FromArgb(43,45,49));
                    using var pen = new Pen(Color.WhiteSmoke,1.6f);
                    if (tool == Tool.Rotate || tool == Tool.Transform) g.DrawArc(pen,9,9,18,18,20,310);
                    if (tool == Tool.Move || tool == Tool.Transform)
                    {
                        pen.StartCap = pen.EndCap = LineCap.ArrowAnchor;
                        g.DrawLine(pen,4,18,32,18); g.DrawLine(pen,18,4,18,32);
                    }
                    if (tool == Tool.Rotate)
                    {
                        pen.StartCap = pen.EndCap = LineCap.ArrowAnchor;
                        g.DrawArc(pen,5,13,26,10,0,180);
                    }
                    if (tool == Tool.Scale || tool == Tool.Transform)
                    {
                        g.FillRectangle(Brushes.WhiteSmoke,23,6,7,7);
                        if (tool == Tool.Scale) { g.DrawRectangle(pen,7,20,9,9); g.DrawLine(pen,13,23,26,10); }
                    }
                };
                button.Click += (_,_) =>
                {
                    CancelDrag();
                    _tool = _tool == tool ? Tool.Orbit : tool;
                    Focus();
                    Invalidate(true);
                };
                _toolTips.SetToolTip(button,tool+" selected part • Click again to orbit");
                Controls.Add(button);
                _buttons.Add(button);
            }
        }

        private PointF Project(Vector3 world)
        {
            var v = Vector3.Transform(world-_center,Camera)*Pixels;
            return new PointF(Width/2f+v.X, Height/2f+v.Y);
        }

        private PointF CenterOf(RenderPart part) => Project((part.Vertices.Aggregate(Vector3.Min)+part.Vertices.Aggregate(Vector3.Max))/2);
        private void DrawTools(Graphics g)
        {
            if (_tool == Tool.Orbit) return;
            string hint = Active == null ? "Select a visible part in the parts list" :
                "Drag to edit   •   Middle drag to orbit   •   Esc to cancel";
            TextRenderer.DrawText(g,hint,Font,new Point(54,12),Color.White,Color.FromArgb(45,47,51));
            if (Active is not RenderPart part) return;
            var c = CenterOf(part);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.White,3);
            if (_tool is Tool.Rotate or Tool.Transform) g.DrawEllipse(pen,c.X-52,c.Y-52,104,104);
            if (_tool is Tool.Scale or Tool.Transform)
            {
                g.DrawLine(pen,c.X,c.Y,c.X+31,c.Y-31);
                g.FillRectangle(Brushes.White,c.X+25,c.Y-37,12,12);
            }
            if (_tool is Tool.Move or Tool.Transform)
            {
                pen.EndCap = LineCap.ArrowAnchor;
                pen.Color = Color.Salmon; g.DrawLine(pen,c.X,c.Y,c.X+78,c.Y);
                pen.Color = Color.LightGreen; g.DrawLine(pen,c.X,c.Y,c.X,c.Y-78);
            }
            g.FillEllipse(Brushes.White,c.X-5,c.Y-5,10,10);
        }

        private bool BeginEdit(Point mouse)
        {
            if (CanEdit?.Invoke() != true || _tool == Tool.Orbit || Active is not RenderPart p || Pixels <= 0) return false;
            _origin = CenterOf(p);
            float x = mouse.X-_origin.X, y = mouse.Y-_origin.Y;
            _axis = Math.Abs(y)<8 && x>9 && x<83 ? 1 : Math.Abs(x)<8 && y < -9 && y > -83 ? 2 : 0;
            _handle = _tool;
            if (_tool == Tool.Transform)
            {
                float radius = MathF.Sqrt(x*x+y*y);
                if (Math.Abs(x-31)<10 && Math.Abs(y+31)<10) _handle = Tool.Scale;
                else if (_axis != 0 || radius<18) _handle = Tool.Move;
                else if (Math.Abs(radius-52)<10) _handle = Tool.Rotate;
                else return false;
            }
            _pose = p.Transform;
            if (!Matrix4x4.Invert(_pose,out _inverse)) return false;
            Pause?.Invoke();
            _pivot = (p.Vertices.Aggregate(Vector3.Min)+p.Vertices.Aggregate(Vector3.Max))/2;
            _before = p.LocalVertices.ToArray();
            _turn = Matrix4x4.Identity;
            _lastMouse = mouse;
            Focus();
            Capture = true;
            return true;
        }

        private void Preview(Point mouse)
        {
            if (_before == null || Active is not RenderPart part) return;
            float dx = mouse.X-_lastMouse.X, dy = mouse.Y-_lastMouse.Y;
            var view = Camera;
            var back = Matrix4x4.Transpose(view);
            Matrix4x4 change;
            if (_handle == Tool.Move)
            {
                var delta = new Vector3(_axis==2?0:dx,_axis==1?0:dy,0)/Pixels;
                change = Matrix4x4.CreateTranslation(Vector3.TransformNormal(delta,back));
            }
            else if (_handle == Tool.Scale)
                change = Matrix4x4.CreateScale(MathF.Exp(Math.Clamp((dx-dy)/150f,-4,4)));
            else
            {
                float Angle(Point pt) => MathF.Atan2(pt.Y-_origin.Y,pt.X-_origin.X);
                change = view*Matrix4x4.CreateRotationZ(Angle(mouse)-Angle(_lastMouse))*back;
                _turn = _pose*change*_inverse;
            }
            var edit = _pose*Matrix4x4.CreateTranslation(-_pivot)*change*Matrix4x4.CreateTranslation(_pivot)*_inverse;
            for(int i=0;i<_before.Length;i++) part.LocalVertices[i] = Vector3.Transform(_before[i],edit);
            part.ApplyTransform(_pose);
            Invalidate();
        }

        private void CancelDrag()
        {
            if (_before != null && Active is RenderPart part)
            {
                _before.CopyTo(part.LocalVertices,0);
                part.ApplyTransform(_pose);
            }
            _before = null;
            _dragging = false;
            Capture = false;
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && _before != null) CancelDrag();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData != Keys.Escape || _before == null) return base.ProcessCmdKey(ref msg,keyData);
            CancelDrag();
            return true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (_before != null) { if (e.Button == MouseButtons.Right) CancelDrag(); return; }
            if (e.Button == MouseButtons.Left && BeginEdit(e.Location)) return;
            _dragging = e.Button is MouseButtons.Left or MouseButtons.Middle;
            _lastMouse = e.Location;
            Capture = _dragging;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_before != null && e.Button != MouseButtons.Left) return;
            try
            {
                if (_before != null && Active is RenderPart part && _lastMouse != e.Location)
                {
                    Preview(e.Location);
                    Commit!(_selectedPart,part.LocalVertices,_turn);
                    _before = null;
                    if (!_turn.IsIdentity && part.LocalNormals is Vector3[] normals)
                        for (int i=0;i<normals.Length;i++) normals[i]=Vector3.TransformNormal(normals[i],_turn);
                    part.ApplyTransform(_pose);
                }
            }
            catch(Exception ex)
            {
                CancelDrag();
                MessageBox.Show(this,ex.Message,"Transform failed");
            }
            finally { CancelDrag(); }
        }
    }
}
