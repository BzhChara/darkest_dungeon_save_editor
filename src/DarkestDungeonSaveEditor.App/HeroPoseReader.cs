using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

namespace DarkestDungeonSaveEditor.App;

// Static character-sheet sampling for the game's Spine 2.1 binary assets.
// Geometry stays in skeleton space. Only texture coordinates depend on the skin's PNG size.
internal sealed class HeroPoseReader
{
    internal sealed record Part(Vector2[] Points, Vector2[] Texels, int[] Indices, Vector4 Color);
    private sealed record Region(Vector2 Origin, Vector2 Size, Vector2 Original, Vector2 Offset, bool Rotated)
    {
        internal Vector2 Texel(Vector2 uv) => Origin + (Rotated
            ? new Vector2(uv.Y * Size.Y, (1 - uv.X) * Size.X) : uv * Size);
    }

    private sealed class Bone(int parent, Vector2 offset, Vector2 scale, float degrees)
    {
        public int Parent = parent;
        public Vector2 Offset = offset, Scale = scale;
        public float Angle = degrees;
        public bool FlipX, FlipY, InheritSize, InheritAngle;
        private Matrix3x2 _world;

        public void Place(Bone[] bones)
        {
            if (Parent >= 0)
            {
                var p = bones[Parent];
                Offset = p.Project(Offset);
                if (InheritSize) Scale *= p.Scale;
                if (InheritAngle) Angle += p.Angle;
                FlipX ^= p.FlipX;
                FlipY ^= p.FlipY;
            }
            _world = Matrix3x2.CreateScale(Scale) * Matrix3x2.CreateRotation(Angle * (MathF.PI / 180))
                * Matrix3x2.CreateScale(FlipX ? -1 : 1, FlipY ? -1 : 1) * Matrix3x2.CreateTranslation(Offset);
        }

        public Vector2 Project(Vector2 v) => Vector2.Transform(v, _world);
    }

    private sealed class Slot(int bone, Vector4 color, string? attachment)
    {
        public int Bone = bone;
        public Vector4 Color = color;
        public string? Attachment = attachment;
    }

    private sealed record Mesh(string Region, Vector2[] UV, int[] Triangles, float[] Data, Vector4 Color, int Type);
    private readonly BinaryReader _data;
    private readonly Dictionary<string, Region> _regions = new(StringComparer.Ordinal);
    private Vector2? _pageSize;
    private readonly Dictionary<(int Slot, string Key), Mesh> _meshes = [];
    private readonly Dictionary<(int Slot, string Key), (int Start, float[] Values)> _deformations = [];
    private readonly Bone[] _bones;
    private readonly Slot[] _slots;
    private readonly int[] _order;
    private readonly bool _extra;

    private int Count(int max = 65536)
    {
        int n = _data.Read7BitEncodedInt();
        if (n < 0 || n > max || n > _data.BaseStream.Length) throw new InvalidDataException();
        return n;
    }

    private string? Text()
    {
        int n = Count() - 1;
        if (n < 0) return null;
        var bytes = _data.ReadBytes(n);
        if (bytes.Length != n) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private float Number()
    {
        var f = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReverseEndianness(_data.ReadInt32()));
        return float.IsFinite(f) ? f : throw new InvalidDataException();
    }

    private Vector2 Pair() => new(Number(), Number());
    private Vector4 Tint() => new Vector4(_data.ReadByte(), _data.ReadByte(), _data.ReadByte(), _data.ReadByte()) / 255;
    private float[] Numbers(int count)
    {
        if (count > (_data.BaseStream.Length - _data.BaseStream.Position) / sizeof(float)) throw new InvalidDataException();
        var values = new float[count];
        for (int i = 0; i < count; ++i) values[i] = Number();
        return values;
    }

    private HeroPoseReader(BinaryReader data, string atlas)
    {
        _data = data;
        ReadAtlas(atlas);
        Text();
        if (Text()?.StartsWith("2.1.", StringComparison.Ordinal) != true) throw new InvalidDataException();
        Pair();
        _extra = _data.ReadBoolean();
        if (_extra) Text();
        _bones = new Bone[Count(8192)];
        for (int i = 0; i < _bones.Length; ++i)
        {
            Text();
            var bone = new Bone(Count(i) - 1, Pair(), Pair(), Number());
            Number(); // length
            bone.FlipX = _data.ReadBoolean();
            bone.FlipY = _data.ReadBoolean();
            bone.InheritSize = _data.ReadBoolean();
            bone.InheritAngle = _data.ReadBoolean();
            if (_extra) Tint();
            _bones[i] = bone;
        }
        for (int n = Count(); n > 0; --n)
        {
            Text();
            for (int k = Count(); k > 0; --k) Count();
            Count(); Number(); _data.ReadByte();
        }
        _slots = new Slot[Count(8192)];
        for (int i = 0; i < _slots.Length; ++i)
        {
            Text();
            _slots[i] = new Slot(Count(_bones.Length - 1), Tint(), Text());
            Count(); // blend
        }
        _order = Enumerable.Range(0, _slots.Length).ToArray();
        ReadSkin(true);
        for (int n = Count(); n > 0; --n) { Text(); ReadSkin(false); }
        for (int n = Count(); n > 0; --n) { Text(); _data.Read7BitEncodedInt(); Number(); Text(); }
        if (Count() > 0) ReadFirstFrame();
        foreach (var bone in _bones) bone.Place(_bones);
    }

    private void ReadAtlas(string path)
    {
        // The first name introduces the page. Its size describes the coordinate
        // system of every region, even when the selected skin uses a smaller PNG.
        bool pageName = true;
        string? key = null;
        var origin = Vector2.Zero;
        var size = Vector2.Zero;
        var original = Vector2.Zero;
        var offset = Vector2.Zero;
        bool rotated = false;
        foreach (var raw in File.ReadLines(path))
        {
            var field = raw.Trim();
            if (field.Length == 0) continue;
            int colon = field.IndexOf(':');
            if (colon < 0)
            {
                if (!pageName) key = field;
                pageName = false;
                continue;
            }
            string value = field[(colon + 1)..].Trim();
            Vector2 Coords()
            {
                var xy = value.Split(',');
                return new(int.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture),
                    int.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture));
            }
            switch (field[..colon])
            {
                case "rotate": rotated = value == "true"; break;
                case "xy": origin = Coords(); break;
                case "size" when key is null:
                    var page = Coords();
                    if (page.X <= 0 || page.Y <= 0) throw new InvalidDataException();
                    _pageSize = page;
                    break;
                case "size": size = Coords(); break;
                case "orig": original = Coords(); break;
                case "offset": offset = Coords(); break;
                case "index" when key is not null:
                    _regions[key] = new(origin, size, original, offset, rotated);
                    break;
            }
        }
    }

    private void ReadSkin(bool keep)
    {
        for (int n = Count(); n > 0; --n)
        {
            int slot = Count(_slots.Length - 1);
            for (int k = Count(); k > 0; --k)
            {
                string key = Text() ?? throw new InvalidDataException();
                var name = Text() ?? key;
                int type = _data.ReadByte();
                if (type == 1) { Numbers(Count()); continue; } // collision polygon
                var region = Text() ?? name;
                Mesh mesh;
                if (type == 0)
                {
                    mesh = new(region, [new(0,1), new(0,0), new(1,0), new(1,1)], [0,1,2,0,2,3],
                        Numbers(7), Tint(), type);
                }
                else if (type is 2 or 3)
                {
                    var uv = new Vector2[Count(131072) / 2];
                    for (int i = 0; i < uv.Length; ++i) uv[i] = Pair();
                    var indices = new int[Count(393216)];
                    for (int i = 0; i < indices.Length; ++i)
                        indices[i] = BinaryPrimitives.ReverseEndianness(_data.ReadUInt16());
                    mesh = new(region, uv, indices, Numbers(Count(1048576)), Tint(), type);
                    Count(); // hull
                    if (_extra)
                    {
                        for (int j = Count(); j > 0; --j) _data.Read7BitEncodedInt();
                        Pair();
                    }
                }
                else throw new InvalidDataException();
                if (keep) _meshes[(slot, key)] = mesh;
            }
        }
    }

    private void Frames(bool curved, Action<bool> consume)
    {
        for (int n = Count(); n > 0; --n)
        {
            consume(Number() == 0);
            if (curved && n > 1 && _data.ReadByte() == 2) { Pair(); Pair(); }
        }
    }

    private void ReadFirstFrame()
    {
        Text(); // Each pose has its own .skel. Only time zero is displayed.
        for (int n = Count(); n > 0; --n)
        {
            var slot = _slots[Count(_slots.Length - 1)];
            for (int k = Count(); k > 0; --k)
                switch (_data.ReadByte())
                {
                    case 3: Frames(false, use => { var a = Text(); if (use) slot.Attachment = a; }); break;
                    case 4: Frames(true, use => { var t = Tint(); if (use) slot.Color = t; }); break;
                    default: throw new InvalidDataException();
                }
        }
        for (int n = Count(); n > 0; --n)
        {
            var b = _bones[Count(_bones.Length - 1)];
            for (int k = Count(); k > 0; --k)
                switch (_data.ReadByte())
                {
                    case 0: Frames(true, use => { var s = Pair(); if (use) b.Scale *= s; }); break;
                    case 1: Frames(true, use => { var a = Number(); if (use) b.Angle += a; }); break;
                    case 2: Frames(true, use => { var v = Pair(); if (use) b.Offset += v; }); break;
                    case 5: Frames(false, use => { var f = _data.ReadBoolean(); if (use) b.FlipX = f; }); break;
                    case 6: Frames(false, use => { var f = _data.ReadBoolean(); if (use) b.FlipY = f; }); break;
                    default: throw new InvalidDataException();
                }
        }
        for (int n = Count(); n > 0; --n)
        {
            Count();
            Frames(true, _ => { Number(); _data.ReadByte(); });
        }
        for (int n = Count(); n > 0; --n)
        {
            int skin = Count();
            for (int k = Count(); k > 0; --k)
            {
                int slot = Count(_slots.Length - 1);
                for (int m = Count(); m > 0; --m)
                {
                    string key = Text() ?? throw new InvalidDataException();
                    Frames(true, use =>
                    {
                        int length = Count(1048576);
                        if (length == 0) return;
                        int start = Count(1048576);
                        var coordinates = Numbers(length);
                        if (use && skin == 0) _deformations[(slot, key)] = (start, coordinates);
                    });
                }
            }
        }
        if (Count() == 0) return;
        var moves = new Dictionary<int, int>();
        for (int n = Count(_slots.Length); n > 0; --n)
        {
            int slot = Count(_slots.Length - 1);
            moves[slot] = slot + _data.Read7BitEncodedInt();
        }
        if (Number() != 0) return;
        var remaining = new Queue<int>(_order.Where(i => !moves.ContainsKey(i)));
        Array.Fill(_order, -1);
        foreach (var (from, to) in moves) _order[to] = from;
        for (int i = 0; i < _order.Length; ++i)
            if (_order[i] < 0) _order[i] = remaining.Dequeue();
    }

    private Part[] Parts(Vector2 textureSize)
    {
        var texelScale = _pageSize is { } page ? textureSize / page : Vector2.One;
        var parts = new List<Part>();
        foreach (int index in _order)
        {
            var slot = _slots[index];
            if (slot.Attachment is not { } key || slot.Color.W <= 0 ||
                !_meshes.TryGetValue((index, key), out var mesh) || mesh.Color.W <= 0) continue;
            if (!_regions.TryGetValue(mesh.Region, out var region)) throw new InvalidDataException();
            var bone = _bones[slot.Bone];
            var points = new Vector2[mesh.UV.Length];
            var a = mesh.Data;
            if (mesh.Type == 0)
            {
                var dimensions = new Vector2(a[5], a[6]);
                var rotate = Matrix3x2.CreateRotation(a[4] * MathF.PI / 180);
                for (int i = 0; i < 4; ++i)
                {
                    var fraction = new Vector2(mesh.UV[i].X, 1 - mesh.UV[i].Y);
                    var center = (region.Offset + region.Size * fraction) / region.Original - new Vector2(.5f);
                    var local = center * dimensions * new Vector2(a[2], a[3]);
                    points[i] = bone.Project(Vector2.Transform(local, rotate) + new Vector2(a[0], a[1]));
                }
            }
            else
            {
                _deformations.TryGetValue((index, key), out var deform);
                int cursor = 0, delta = 0;
                float Next()
                {
                    int k = delta++ - deform.Start;
                    return a[cursor++] + (deform.Values != null && (uint)k < deform.Values.Length ? deform.Values[k] : 0);
                }
                for (int i = 0; i < points.Length; ++i)
                {
                    if (mesh.Type == 2) points[i] = bone.Project(new(Next(), Next()));
                    else
                        for (int k = (int)a[cursor++]; k > 0; --k)
                        {
                            var joint = _bones[(int)a[cursor++]];
                            points[i] += joint.Project(new(Next(), Next())) * a[cursor++];
                        }
                }
            }
            var texels = mesh.UV.Select(uv => region.Texel(uv) * texelScale).ToArray();
            parts.Add(new(points, texels, mesh.Triangles, slot.Color * mesh.Color));
        }
        return parts.ToArray();
    }

    internal static Part[] Load(string skeleton, string atlas, Vector2 textureSize)
    {
        using var data = new BinaryReader(File.OpenRead(skeleton));
        return new HeroPoseReader(data, atlas).Parts(textureSize);
    }
}
