using System.Buffers.Binary;
using System.Text;

namespace SheepAssistant.Core;

// The original client sends an AMF0 envelope and may receive AMF3 values.
public static class Amf
{
    public const int Limit = 8 * 1024 * 1024;
    const int Items = 250000, Depth = 32;
    static readonly UTF8Encoding Utf = new(false, true);
    public static Dictionary<string, object?> Obj(params (string Key, object? Value)[] fields) =>
        fields.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    static void Key(string k)
    {
        if (string.IsNullOrEmpty(k) || k is "__proto__" or "prototype" or "constructor")
            throw new InvalidDataException("AMF 属性无效");
    }
    sealed class Reader(byte[] bytes)
    {
        int pos;
        public ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || n > bytes.Length - pos) throw new InvalidDataException("AMF 数据截断");
            var result = bytes.AsSpan(pos, n); pos += n; return result;
        }
        public byte Byte() => Take(1)[0];
        public int U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public int I32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public double Double() => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(Take(8)));
        public int U29()
        {
            int n = 0;
            for (int i = 0; i < 3; i++)
            {
                var b = Byte(); n = (n << 7) | (b & 127);
                if ((b & 128) == 0) return n;
            }
            return (n << 8) | Byte();
        }
        public string Text(int n) => Utf.GetString(Take(n));
        public int Remaining => bytes.Length - pos;
        public void Finish() { if (Remaining != 0) throw new InvalidDataException("AMF 存在多余字节"); }
    }
    static DateTimeOffset Date(double ms)
    {
        if (!double.IsFinite(ms) || ms < -62135596800000d || ms > 253402300799999d)
            throw new InvalidDataException("AMF 时间无效");
        return DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
    }
    sealed class Decoder(Reader r)
    {
        readonly List<object> refs0 = [];
        readonly List<(int Kind, object Value)> refs3 = [];
        readonly List<string> strings = [];
        readonly List<(bool Dynamic, string[] Keys)> traits = [];
        int count;
        void Check(int d) { if (d > Depth || ++count > Items) throw new InvalidDataException("AMF 深度或数量超限"); }
        static T Add<T>(List<T> l, T v) { if (l.Count >= Items) throw new InvalidDataException("AMF 引用超限"); l.Add(v); return v; }
        static T Get<T>(List<T> l, int i) => i >= 0 && i < l.Count ? l[i] : throw new InvalidDataException("AMF 引用无效");
        static int Size(int n) => n >= 0 && n <= Items ? n : throw new InvalidDataException("AMF 数组超限");
        string Str()
        {
            var h = r.U29();
            if ((h & 1) == 0) return Get(strings, h >> 1);
            var s = r.Text(h >> 1); return s.Length == 0 ? s : Add(strings, s);
        }
        object Ref(int h, int kind)
        {
            var x = Get(refs3, h >> 1);
            return x.Kind == kind ? x.Value : throw new InvalidDataException("AMF 引用类型无效");
        }
        void Prop(Dictionary<string, object?> o, string k, object? value)
        {
            Key(k); if (!o.TryAdd(k, value)) throw new InvalidDataException("AMF 重复属性");
        }
        public object? Read0(int d = 0, int marker = -1)
        {
            Check(d);
            switch (marker < 0 ? r.Byte() : marker)
            {
                case 0: return r.Double();
                case 1: return r.Byte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("AMF 布尔值无效") };
                case 2: return r.Text(r.U16());
                case 3: return Properties(d);
                case 5: case 6: return null;
                case 7: return Get(refs0, r.U16());
                case 8: r.I32(); return Properties(d);
                case 10:
                    var n = Size(r.I32()); var a = new List<object?>(n); Add(refs0, a);
                    for (int i = 0; i < n; i++) a.Add(Read0(d + 1));
                    return a;
                case 11: var date = Date(r.Double()); r.U16(); return date;
                case 12: return r.Text(r.I32());
                case 17: return Read3(d + 1);
                default: throw new InvalidDataException("不支持的 AMF0 类型");
            }
        }
        Dictionary<string, object?> Properties(int d)
        {
            var o = Obj(); Add(refs0, o);
            while (true)
            {
                var k = r.Text(r.U16()); var m = r.Byte();
                if (k.Length == 0 && m == 9) return o;
                Prop(o, k, Read0(d + 1, m));
            }
        }
        object? Read3(int d)
        {
            Check(d); var kind = r.Byte();
            switch (kind)
            {
                case 0: case 1: return null;
                case 2: return false;
                case 3: return true;
                case 4: var x = r.U29(); return (x & 0x10000000) != 0 ? x - 0x20000000 : x;
                case 5: return r.Double();
                case 6: return Str();
                case 8:
                {
                    var h = r.U29(); if ((h & 1) == 0) return Ref(h, kind);
                    if (h != 1) throw new InvalidDataException("AMF 日期头无效");
                    var v = Date(r.Double()); Add(refs3, (kind, v)); return v;
                }
                case 12:
                {
                    var h = r.U29(); if ((h & 1) == 0) return Ref(h, kind);
                    var v = r.Take(h >> 1).ToArray(); Add(refs3, (kind, v)); return v;
                }
                case 9:
                {
                    var h = r.U29(); if ((h & 1) == 0) return Ref(h, kind);
                    var n = Size(h >> 1); var k = Str();
                    if (k.Length != 0)
                    {
                        var o = Obj(); Add(refs3, (kind, o));
                        do { Prop(o, k, Read3(d + 1)); k = Str(); } while (k.Length != 0);
                        for (int i = 0; i < n; i++) Prop(o, i.ToString(System.Globalization.CultureInfo.InvariantCulture), Read3(d + 1));
                        return o;
                    }
                    var a = new List<object?>(n); Add(refs3, (kind, a));
                    for (int i = 0; i < n; i++) a.Add(Read3(d + 1));
                    return a;
                }
                case 10:
                {
                    var h = r.U29(); if ((h & 1) == 0) return Ref(h, kind);
                    (bool Dynamic, string[] Keys) t;
                    if ((h & 2) == 0) t = Get(traits, h >> 2);
                    else
                    {
                        if ((h & 4) != 0 || Str().Length != 0) throw new InvalidDataException("不支持的 AMF3 对象类型");
                        var keys = new string[Size(h >> 4)];
                        for (int i = 0; i < keys.Length; i++) { keys[i] = Str(); Key(keys[i]); }
                        if (keys.Distinct().Count() != keys.Length) throw new InvalidDataException("AMF trait 重复");
                        t = Add(traits, ((h & 8) != 0, keys));
                    }
                    var o = Obj(); Add(refs3, (kind, o));
                    foreach (var k in t.Keys) Prop(o, k, Read3(d + 1));
                    if (t.Dynamic) for (string k; (k = Str()).Length != 0;) Prop(o, k, Read3(d + 1));
                    return o;
                }
                default: throw new InvalidDataException("不支持的 AMF3 类型");
            }
        }
    }
    public static (string Target, string Response, object? Value) Unpack(byte[] bytes)
    {
        if (bytes.Length > Limit) throw new InvalidDataException("AMF 响应超过 8 MiB");
        var r = new Reader(bytes);
        if (r.U16() is not (0 or 3) || r.U16() != 0 || r.U16() != 1) throw new InvalidDataException("AMF 信封无效");
        var target = r.Text(r.U16()); var response = r.Text(r.U16()); var n = r.I32();
        var body = new Reader(r.Take(n is 0 or -1 ? r.Remaining : n).ToArray()); r.Finish();
        var value = new Decoder(body).Read0(); body.Finish(); return (target, response, value);
    }
    public static byte[] Packet(string target, string response, object? value)
    {
        using var s = new MemoryStream();
        void B(int b) => s.WriteByte((byte)b);
        void N(int n, int len)
        {
            if (n < 0 || (len == 2 && n > ushort.MaxValue)) throw new InvalidDataException("AMF 长度超限");
            for (int i = len - 1; i >= 0; i--) B(n >> (i * 8));
        }
        void Text(string t, int len = 2) { var b = Utf.GetBytes(t); N(b.Length, len); s.Write(b); }
        void D(double n) { if (!double.IsFinite(n)) throw new InvalidDataException("AMF 数值无效"); Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, BitConverter.DoubleToInt64Bits(n)); s.Write(b); }
        int count = 0;
        void Write(object? v, int d)
        {
            if (d > Depth || ++count > Items) throw new InvalidDataException("AMF 结构超限");
            switch (v)
            {
                case null: B(5); break;
                case bool b: B(1); B(b ? 1 : 0); break;
                case string t: var large = Utf.GetByteCount(t) > ushort.MaxValue; B(large ? 12 : 2); Text(t, large ? 4 : 2); break;
                case DateTimeOffset date: B(11); D(date.ToUnixTimeMilliseconds()); N(0, 2); break;
                case Dictionary<string, object?> o: B(3); foreach (var (k, val) in o) { Key(k); Text(k); Write(val, d + 1); } N(0, 2); B(9); break;
                case IEnumerable<object?> a: var arr = a.ToArray(); B(10); N(arr.Length, 4); foreach (var val in arr) Write(val, d + 1); break;
                case int or long or double or float or decimal: B(0); D(Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture)); break;
                default: throw new InvalidDataException("不支持的 AMF 写入类型");
            }
        }
        N(0, 2); N(0, 2); N(1, 2); Text(target); Text(response); var p = s.Position; N(0, 4);
        Write(value, 0); var end = s.Position;
        if (end > Limit) throw new InvalidDataException("AMF 包过大");
        s.Position = p; N(checked((int)(end - p - 4)), 4); return s.ToArray();
    }
}
