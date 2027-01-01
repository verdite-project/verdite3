using System.Buffers.Binary;
using System.Numerics;
using RecompOne.Runtime.Cdrom;

namespace Kf3.QuickSlots;

/// <summary>
/// An item's model as the disc has it: the one the menu turns beside a list. CD/COM/ITEM.T's
/// entry of the item's own number, a TMD of one part whose faces are all textured. Read off
/// the disc image and never through the game, whose own disc and memory are left alone.
/// </summary>
sealed class ItemModel
{
    public readonly record struct Corner(int Vertex, int Normal, int U, int V);
    public readonly record struct Face(Corner[] Corners, int Page, int Palette, bool SeeThrough);

    public readonly Vector3[] Vertices, Normals;
    public readonly Face[] Faces;

    const string Archive = "CD/COM/ITEM.T";
    const int SectorBytes = 2048, Header = 12, VectorBytes = 8, MostVectors = 4096, MostFaces = 4096;
    const int Textured = 0x04, SeeThroughBit = 0x02, Quad = 0x08, Gouraud = 0x10, Polygon = 0x20;

    ItemModel(byte[] d)
    {
        int Word(int at) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(at));
        int Half(int at) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(at));
        Vector3[] Vectors(int at, int count)
        {
            if (count is < 0 or > MostVectors) throw new InvalidDataException($"{count} vectors");
            var v = new Vector3[count];
            for (int i = 0; i < count; i++)
                v[i] = new Vector3((short)Half(at + i * VectorBytes), (short)Half(at + i * VectorBytes + 2), (short)Half(at + i * VectorBytes + 4));
            return v;
        }

        Vertices = Vectors(Word(Header) + Header, Word(Header + 4));
        Normals = Vectors(Word(Header + 8) + Header, Word(Header + 12));
        int next = Word(Header + 16) + Header, left = Word(Header + 20);
        if (left is < 0 or > MostFaces) throw new InvalidDataException($"{left} faces");

        var faces = new List<Face>(left);
        for (; left > 0; left--)
        {
            int words = d[next + 1], code = d[next + 3], body = next + 4;
            next = body + words * 4;
            if ((code & 0xE0) != Polygon || (code & Textured) == 0) continue;   // the game draws no others
            int corners = (code & Quad) != 0 ? 4 : 3, ids = body + corners * 4;
            var c = new Corner[corners];
            for (int i = 0; i < corners; i++)
            {
                // A flat face has one normal and then its vertices; a smooth one has them in pairs.
                bool smooth = (code & Gouraud) != 0;
                int normal = Half(ids + (smooth ? i * 4 : 0)), vertex = Half(ids + (smooth ? i * 4 + 2 : 2 + i * 2));
                if (vertex >= Vertices.Length || normal >= Normals.Length) throw new InvalidDataException("a face's corner is not in the model");
                c[i] = new Corner(vertex, normal, d[body + i * 4], d[body + i * 4 + 1]);
            }
            faces.Add(new Face(c, Half(body + 6), Half(body + 2), (code & SeeThroughBit) != 0));
        }
        Faces = [.. faces];
    }

    /// <summary>Null, with a line in the log, when the disc has no such model.</summary>
    public static ItemModel? Read(DiscFs disc, int item)
    {
        try
        {
            if (!disc.Locate(Archive, out int start, out uint size)) throw new InvalidDataException($"no {Archive}");
            // u16 count, then u16 first sectors, one past the last entry's included.
            var table = disc.ReadSector(start);
            int from = table[2 + item * 2] | table[3 + item * 2] << 8, to = table[4 + item * 2] | table[5 + item * 2] << 8;
            if (to <= from || (long)to * SectorBytes > size) throw new InvalidDataException($"entry {item} is empty");
            var model = new ItemModel(disc.ReadSectors(start + from, (to - from) * SectorBytes));
            return model.Faces.Length > 0 ? model : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            Console.Error.WriteLine($"[KF3] quick slots: no picture for item {item}: {e.Message}");
            return null;
        }
    }
}
