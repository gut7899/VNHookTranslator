using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace VNHook
{
    /// <summary>One word of analysed text: how it is written and what the dictionary says about it.</summary>
    public sealed class Morph
    {
        public string Lead = "";            // spaces skipped before the word
        public string Surface = "";
        public string[] Features = new string[0];
        public bool Unknown;                // not in the dictionary (guessed from the kind of characters)

        /// <summary>Feature <paramref name="i"/>, or "" when it is missing or "*".</summary>
        public string F(int i) => i < Features.Length && Features[i] != "*" ? Features[i] : "";
    }

    /// <summary>
    /// Splits Japanese text into words with a compiled MeCab dictionary (the app ships UniDic): sys.dic holds the
    /// words, matrix.bin how well two words follow each other, char.bin the kinds of characters and unk.dic what to
    /// do with words that aren't in the dictionary. It builds the same word lattice with the same costs as MeCab
    /// 0.996, so the text is split the way MeCab splits it. The files are memory-mapped, read-only: one instance
    /// can be used from several threads at once.
    /// </summary>
    public sealed unsafe class Mecab : IDisposable
    {
        const int MaxGroupingSize = 24;     // MeCab's default (UniDic's dicrc leaves it unset)

        sealed class Mapped : IDisposable
        {
            readonly FileStream stream;
            readonly MemoryMappedFile file;
            readonly MemoryMappedViewAccessor view;
            public readonly byte* Ptr;
            public readonly long Length;

            public Mapped(string path)
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                Length = stream.Length;
                if (Length < 8) throw new InvalidDataException(Path.GetFileName(path) + " is empty");
                file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, null, HandleInheritability.None, false);
                view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                byte* p = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                Ptr = p + view.PointerOffset;
            }

            public void Dispose()
            {
                try { view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                view.Dispose();
                file.Dispose();
                stream.Dispose();
            }
        }

        /// <summary>A compiled dictionary: a double-array trie of the words' UTF-8 bytes, the token table and the features.</summary>
        sealed class Dic
        {
            readonly Mapped map;
            readonly byte* da;
            readonly long units;
            readonly byte* tokens;
            readonly long tokenCount;
            readonly byte* features;
            readonly long featureSize;

            public Dic(string path)
            {
                map = new Mapped(path);
                byte* p = map.Ptr;
                uint version = *(uint*)(p + 4), dsize = *(uint*)(p + 24), tsize = *(uint*)(p + 28), fsize = *(uint*)(p + 32);
                if (version != 102) throw new InvalidDataException(Path.GetFileName(path) + ": unsupported dictionary version " + version);
                string charset = Encoding.ASCII.GetString(Bytes(p + 40, 32)).TrimEnd('\0').ToLowerInvariant();
                if (charset.Replace("-", "") != "utf8") throw new InvalidDataException(Path.GetFileName(path) + " is in " + charset + ", not UTF-8");
                if (72L + dsize + tsize + fsize > map.Length) throw new InvalidDataException(Path.GetFileName(path) + " is cut short");
                da = p + 72;
                units = dsize / 8;
                tokens = da + dsize;
                tokenCount = tsize / 16;
                features = tokens + tsize;
                featureSize = fsize;
            }

            int Base(long i) => *(int*)(da + i * 8);
            uint Check(long i) => *(uint*)(da + i * 8 + 4);

            /// <summary>Every dictionary key that starts <paramref name="key"/>: its value and length in bytes (Darts).</summary>
            public int PrefixSearch(byte* key, int len, int[] values, int[] lengths)
            {
                int found = 0;
                long b = Base(0);
                for (int i = 0; i < len; i++)
                {
                    if (b >= 0 && b < units)
                    {
                        int n = Base(b);
                        if ((uint)b == Check(b) && n < 0 && found < values.Length) { values[found] = -n - 1; lengths[found] = i; found++; }
                    }
                    long p = b + key[i] + 1;
                    if (p < 0 || p >= units || (uint)b != Check(p)) return found;
                    b = Base(p);
                }
                if (b >= 0 && b < units)
                {
                    int n = Base(b);
                    if ((uint)b == Check(b) && n < 0 && found < values.Length) { values[found] = -n - 1; lengths[found] = len; found++; }
                }
                return found;
            }

            /// <summary>The value stored for exactly <paramref name="key"/>, or -1.</summary>
            public int ExactMatch(byte[] key)
            {
                long b = Base(0);
                foreach (byte c in key)
                {
                    long p = b + c + 1;
                    if (p < 0 || p >= units || (uint)b != Check(p)) return -1;
                    b = Base(p);
                }
                if (b < 0 || b >= units) return -1;
                int n = Base(b);
                return (uint)b == Check(b) && n < 0 ? -n - 1 : -1;
            }

            public void ReadToken(long index, Node node)
            {
                if (index < 0 || index >= tokenCount) throw new InvalidDataException("token out of range");
                byte* t = tokens + index * 16;
                node.L = *(ushort*)t;
                node.R = *(ushort*)(t + 2);
                node.WCost = *(short*)(t + 6);
                node.Feature = *(uint*)(t + 8);
                node.Dic = this;
            }

            public string FeatureAt(uint offset)
            {
                if (offset >= featureSize) return "";
                byte* s = features + offset;
                int n = 0;
                while (offset + n < featureSize && s[n] != 0) n++;
                return new string((sbyte*)s, 0, n, Encoding.UTF8);
            }

            public void Dispose() => map.Dispose();
        }

        sealed class Node
        {
            public int Begin, Length, RLength;      // bytes: where the word starts (after spaces), its length, and with the spaces
            public ushort L, R;
            public short WCost;
            public uint Feature;
            public Dic Dic;
            public bool Unknown;
            public long Cost;
            public Node Prev, BNext, ENext;
        }

        // char.bin: the categories (KANJI, HIRAGANA, …) and, for each UCS-2 character, a packed CharInfo:
        // type (bits 0-17, one bit per category it belongs to), default type (18-25), length (26-29), group (30), invoke (31).
        static uint Type(uint ci) => ci & 0x3ffff;
        static int DefaultType(uint ci) => (int)((ci >> 18) & 0xff);
        static int CatLength(uint ci) => (int)((ci >> 26) & 0xf);
        static bool Group(uint ci) => ((ci >> 30) & 1) != 0;
        static bool Invoke(uint ci) => (ci >> 31) != 0;
        static bool IsKindOf(uint a, uint b) => (Type(a) & Type(b)) != 0;

        readonly Dic sys, unk;
        readonly Mapped matrixMap;
        readonly short* matrix;
        readonly int lsize, rsize;
        readonly uint[] charMap;
        readonly string[] categories;
        readonly int[] unkStart, unkCount;
        readonly uint spaceInfo;

        public Mecab(string dir)
        {
            foreach (var f in new[] { "sys.dic", "unk.dic", "matrix.bin", "char.bin" })
                if (!File.Exists(Path.Combine(dir, f))) throw new FileNotFoundException("the dictionary is missing " + f, Path.Combine(dir, f));
            try
            {
                sys = new Dic(Path.Combine(dir, "sys.dic"));
                unk = new Dic(Path.Combine(dir, "unk.dic"));

                matrixMap = new Mapped(Path.Combine(dir, "matrix.bin"));
                lsize = *(ushort*)matrixMap.Ptr;
                rsize = *(ushort*)(matrixMap.Ptr + 2);
                if (4L + 2L * lsize * rsize > matrixMap.Length) throw new InvalidDataException("matrix.bin is cut short");
                matrix = (short*)(matrixMap.Ptr + 4);

                byte[] cb = File.ReadAllBytes(Path.Combine(dir, "char.bin"));
                int ncat = BitConverter.ToInt32(cb, 0);
                if (ncat <= 0 || ncat > 64 || cb.Length < 4 + ncat * 32 + 0xffff * 4) throw new InvalidDataException("char.bin is broken");
                categories = new string[ncat];
                for (int i = 0; i < ncat; i++) categories[i] = Encoding.ASCII.GetString(cb, 4 + i * 32, 32).TrimEnd('\0');
                charMap = new uint[0xffff];
                Buffer.BlockCopy(cb, 4 + ncat * 32, charMap, 0, 0xffff * 4);

                unkStart = new int[ncat];
                unkCount = new int[ncat];
                for (int i = 0; i < ncat; i++)
                {
                    int v = unk.ExactMatch(Encoding.ASCII.GetBytes(categories[i]));
                    if (v < 0) throw new InvalidDataException("unk.dic has no entry for " + categories[i]);
                    unkStart[i] = v >> 8;
                    unkCount[i] = v & 0xff;
                }
                spaceInfo = charMap[0x20];
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            sys?.Dispose();
            unk?.Dispose();
            matrixMap?.Dispose();
        }

        // MeCab's utf8_to_ucs2: characters outside the BMP all count as U+0000.
        static int Ucs2(byte* s, int p, int end, out int mblen)
        {
            int len = end - p;
            byte c = s[p];
            if (c < 0x80) { mblen = 1; return c; }
            if (len >= 2 && (c & 0xe0) == 0xc0) { mblen = 2; return ((c & 0x1f) << 6) | (s[p + 1] & 0x3f); }
            if (len >= 3 && (c & 0xf0) == 0xe0) { mblen = 3; return ((c & 0x0f) << 12) | ((s[p + 1] & 0x3f) << 6) | (s[p + 2] & 0x3f); }
            if (len >= 4 && (c & 0xf8) == 0xf0) { mblen = 4; return 0; }
            if (len >= 5 && (c & 0xfc) == 0xf8) { mblen = 5; return 0; }
            if (len >= 6 && (c & 0xfe) == 0xfc) { mblen = 6; return 0; }
            mblen = 1;
            return 0;
        }

        uint CharInfo(byte* s, int p, int end, out int mblen)
        {
            int code = Ucs2(s, p, end, out mblen);
            return code < charMap.Length ? charMap[code] : charMap[0];
        }

        // Skips characters of the same kind as c (each compared with the one before it), like MeCab.
        int SeekToOtherType(byte* s, int p, int end, uint c, ref uint fail, ref int mblen, out int clen)
        {
            clen = 0;
            while (p != end)
            {
                fail = CharInfo(s, p, end, out mblen);
                if (!IsKindOf(c, fail)) break;
                p += mblen;
                clen++;
                c = fail;
            }
            return p;
        }

        void AddUnknown(ref Node result, uint cinfo, int begin, int begin2, int begin3)
        {
            int t = DefaultType(cinfo);
            if (t >= unkStart.Length) t = 0;
            for (int k = 0; k < unkCount[t]; k++)
            {
                var n = new Node { Begin = begin2, Length = begin3 - begin2, RLength = begin3 - begin, Unknown = true };
                unk.ReadToken(unkStart[t] + k, n);
                n.BNext = result;
                result = n;
            }
        }

        // The words that can start at `begin`: dictionary words first; unknown-word guesses when there are none, or
        // when the kind of character asks for them anyway (MeCab's Tokenizer::lookup).
        Node Lookup(byte* s, int begin, int end, int[] values, int[] lengths)
        {
            if (end - begin > 65535) end = begin + 65535;
            uint cinfo = 0;
            int mblen = 0, clen;
            int begin2 = SeekToOtherType(s, begin, end, spaceInfo, ref cinfo, ref mblen, out clen);
            if (begin2 >= end) return null;

            Node result = null;
            int found = sys.PrefixSearch(s + begin2, end - begin2, values, lengths);
            for (int i = 0; i < found; i++)
            {
                int count = values[i] & 0xff, first = values[i] >> 8;
                for (int j = 0; j < count; j++)
                {
                    var n = new Node { Begin = begin2, Length = lengths[i], RLength = begin2 - begin + lengths[i] };
                    sys.ReadToken(first + j, n);
                    n.BNext = result;
                    result = n;
                }
            }
            if (result != null && !Invoke(cinfo)) return result;

            int begin3 = begin2 + mblen;
            int groupBegin3 = -1;
            if (begin3 > end)
            {
                AddUnknown(ref result, cinfo, begin, begin2, end);
                return result;
            }

            if (Group(cinfo))
            {
                int tmp = begin3;
                uint fail = 0;
                begin3 = SeekToOtherType(s, begin3, end, cinfo, ref fail, ref mblen, out clen);
                if (clen <= MaxGroupingSize) AddUnknown(ref result, cinfo, begin, begin2, begin3);
                groupBegin3 = begin3;
                begin3 = tmp;
            }

            for (int i = 1; i <= CatLength(cinfo); i++)
            {
                if (begin3 > end) break;
                if (begin3 == groupBegin3) continue;
                AddUnknown(ref result, cinfo, begin, begin2, begin3);
                if (begin3 >= end) break;
                int ml;
                if (!IsKindOf(cinfo, CharInfo(s, begin3, end, out ml))) break;
                begin3 += ml;
            }

            if (result == null) AddUnknown(ref result, cinfo, begin, begin2, begin3);
            return result;
        }

        int Cost(Node left, Node right) => matrix[left.R + lsize * right.L] + right.WCost;

        void Connect(int pos, Node right, Node[] endNodes)
        {
            for (; right != null; right = right.BNext)
            {
                long best = long.MaxValue;
                Node bestNode = null;
                for (var left = endNodes[pos]; left != null; left = left.ENext)
                {
                    long cost = left.Cost + Cost(left, right);
                    if (cost < best) { best = cost; bestNode = left; }
                }
                if (bestNode == null) continue;
                right.Prev = bestNode;
                right.Cost = best;
                int x = pos + right.RLength;
                if (x < endNodes.Length)
                {
                    right.ENext = endNodes[x];
                    endNodes[x] = right;
                }
            }
        }

        /// <summary>Splits one line of text (no line breaks) into words, the way MeCab does.</summary>
        public List<Morph> Parse(string text)
        {
            var words = new List<Morph>();
            if (string.IsNullOrEmpty(text)) return words;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            int len = bytes.Length;
            var endNodes = new Node[len + 1];
            var values = new int[512];
            var lengths = new int[512];
            var bos = new Node();
            endNodes[0] = bos;
            var eos = new Node { Begin = len };

            fixed (byte* s = bytes)
            {
                for (int pos = 0; pos < len; pos++)
                {
                    if (endNodes[pos] == null) continue;
                    Connect(pos, Lookup(s, pos, len, values, lengths), endNodes);
                }
            }
            for (int pos = len; pos >= 0; pos--)
                if (endNodes[pos] != null) { Connect(pos, eos, endNodes); break; }

            int covered = len;
            var path = new List<Node>();
            for (var n = eos.Prev; n != null && n != bos; n = n.Prev) path.Add(n);
            path.Reverse();
            int at = 0;
            foreach (var n in path)
            {
                var m = new Morph
                {
                    Lead = n.Begin > at ? Encoding.UTF8.GetString(bytes, at, n.Begin - at) : "",
                    Surface = Encoding.UTF8.GetString(bytes, n.Begin, n.Length),
                    Features = SplitCsv(n.Dic.FeatureAt(n.Feature)),
                    Unknown = n.Unknown,
                };
                words.Add(m);
                at = n.Begin + n.Length;
            }
            if (at < covered)
            {
                // Whatever the lattice couldn't reach (only trailing spaces in practice) is kept as it is.
                string rest = Encoding.UTF8.GetString(bytes, at, covered - at);
                if (words.Count > 0 && rest.Trim().Length == 0) words.Add(new Morph { Lead = rest, Surface = "", Features = new[] { "空白" } });
                else if (rest.Length > 0) words.Add(new Morph { Surface = rest, Unknown = true, Features = new[] { "名詞" } });
            }
            return words;
        }

        static string[] SplitCsv(string s)
        {
            var list = new List<string>();
            var sb = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"')
                {
                    if (quoted && i + 1 < s.Length && s[i + 1] == '"') { sb.Append('"'); i++; }
                    else quoted = !quoted;
                }
                else if (c == ',' && !quoted) { list.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            list.Add(sb.ToString());
            return list.ToArray();
        }

        static byte[] Bytes(byte* p, int n)
        {
            var b = new byte[n];
            for (int i = 0; i < n; i++) b[i] = p[i];
            return b;
        }

        public string[] Categories => (string[])categories.Clone();
    }
}
