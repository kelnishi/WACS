using System;
using System.Collections.Generic;
using System.Text;

namespace LineHost
{
    /// <summary>One row of the line-number matrix (DWARF 5 section 6.2.2).</summary>
    public struct LineRow
    {
        public uint Address;
        public uint Line;
        public ushort Column;
        public ushort File;       // index into LineTable.Files
        public byte Flags;        // IsStmt | EndSequence

        public const byte IsStmt = 1, EndSequence = 2;
    }

    public sealed class LineTable
    {
        public readonly List<LineRow> Rows = new List<LineRow>();
        public readonly List<string> Files = new List<string>();
    }

    /// <summary>
    /// Runs the line-number programs of a .debug_line section, DWARF versions 2
    /// to 5 in the 32-bit and 64-bit formats, and collects the rows they emit.
    /// Written from the DWARF specification (version 5, section 6.2).
    /// </summary>
    public static class DwarfLines
    {
        private ref struct Cursor
        {
            public ReadOnlySpan<byte> Data;
            public int Pos;

            public byte U8() => Data[Pos++];
            public ushort U16() { ushort v = BitConverter.ToUInt16(Data.Slice(Pos, 2)); Pos += 2; return v; }
            public uint U32() { uint v = BitConverter.ToUInt32(Data.Slice(Pos, 4)); Pos += 4; return v; }
            public ulong U64() { ulong v = BitConverter.ToUInt64(Data.Slice(Pos, 8)); Pos += 8; return v; }
            public ulong Offset(bool wide) => wide ? U64() : U32();

            public ulong Uleb()
            {
                ulong v = 0; int shift = 0; byte b;
                do { b = Data[Pos++]; v |= (ulong)(b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
                return v;
            }

            public long Sleb()
            {
                long v = 0; int shift = 0; byte b;
                do { b = Data[Pos++]; v |= (long)(b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
                if (shift < 64 && (b & 0x40) != 0) v |= -1L << shift;
                return v;
            }

            public string CString()
            {
                int end = Pos;
                while (Data[end] != 0) end++;
                string s = Encoding.UTF8.GetString(Data.Slice(Pos, end - Pos));
                Pos = end + 1;
                return s;
            }
        }

        private static string StringAt(ReadOnlySpan<byte> section, ulong offset)
        {
            var c = new Cursor { Data = section, Pos = (int)offset };
            return c.CString();
        }

        public static LineTable Read(ReadOnlySpan<byte> debugLine, ReadOnlySpan<byte> debugLineStr,
                                     ReadOnlySpan<byte> debugStr)
        {
            var table = new LineTable();
            var c = new Cursor { Data = debugLine, Pos = 0 };
            while (c.Pos < debugLine.Length)
                ReadUnit(ref c, table, debugLineStr, debugStr);
            return table;
        }

        private static void ReadUnit(ref Cursor c, LineTable table, ReadOnlySpan<byte> lineStr,
                                     ReadOnlySpan<byte> str)
        {
            ulong unitLength = c.U32();
            bool wide = unitLength == 0xffffffff;
            if (wide) unitLength = c.U64();
            int unitEnd = c.Pos + (int)unitLength;

            ushort version = c.U16();
            if (version < 2 || version > 5) { c.Pos = unitEnd; return; }
            if (version >= 5) { c.U8(); c.U8(); }                 // address_size, segment_selector_size
            ulong headerLength = c.Offset(wide);
            int programStart = c.Pos + (int)headerLength;
            byte minInstLength = c.U8();
            if (version >= 4) c.U8();                             // maximum_operations_per_instruction
            bool defaultIsStmt = c.U8() != 0;
            sbyte lineBase = (sbyte)c.U8();
            byte lineRange = c.U8();
            byte opcodeBase = c.U8();
            var opLengths = new byte[opcodeBase];
            for (int i = 1; i < opcodeBase; i++) opLengths[i] = c.U8();

            // File names of this unit, as indices into table.Files.
            var dirs = new List<string>();
            var files = new List<ushort>();
            if (version >= 5)
            {
                ReadEntries(ref c, wide, lineStr, str, (path, dir) => dirs.Add(path));
                ReadEntries(ref c, wide, lineStr, str, (path, dir) => files.Add(AddFile(table, dirs, path, dir)));
            }
            else
            {
                dirs.Add("");                                     // index 0 is the compilation directory
                for (string d = c.CString(); d.Length > 0; d = c.CString()) dirs.Add(d);
                files.Add(0);                                     // file numbers start at 1
                for (string f = c.CString(); f.Length > 0; f = c.CString())
                {
                    int dir = (int)c.Uleb(); c.Uleb(); c.Uleb();
                    files.Add(AddFile(table, dirs, f, dir));
                }
            }
            c.Pos = programStart;

            uint address = 0, line = 1, file = 1, column = 0;
            bool isStmt = defaultIsStmt;
            while (c.Pos < unitEnd)
            {
                byte op = c.U8();
                if (op >= opcodeBase)
                {
                    int adj = op - opcodeBase;
                    address += (uint)(adj / lineRange * minInstLength);
                    line = (uint)(line + lineBase + adj % lineRange);
                    Emit(table, files, address, line, column, file, isStmt, false);
                    continue;
                }
                switch (op)
                {
                    case 0:
                    {
                        int len = (int)c.Uleb();
                        int next = c.Pos + len;
                        byte sub = c.U8();
                        if (sub == 1)                             // DW_LNE_end_sequence
                        {
                            Emit(table, files, address, line, column, file, isStmt, true);
                            address = 0; line = 1; file = 1; column = 0; isStmt = defaultIsStmt;
                        }
                        else if (sub == 2)                        // DW_LNE_set_address
                            address = len - 1 == 8 ? (uint)c.U64() : c.U32();
                        else if (sub == 3)                        // DW_LNE_define_file
                        {
                            string f = c.CString();
                            files.Add(AddFile(table, dirs, f, (int)c.Uleb()));
                        }
                        c.Pos = next;
                        break;
                    }
                    case 1: Emit(table, files, address, line, column, file, isStmt, false); break;
                    case 2: address += (uint)c.Uleb() * minInstLength; break;
                    case 3: line = (uint)(line + c.Sleb()); break;
                    case 4: file = (uint)c.Uleb(); break;
                    case 5: column = (uint)c.Uleb(); break;
                    case 6: isStmt = !isStmt; break;
                    case 8: address += (uint)((255 - opcodeBase) / lineRange * minInstLength); break;
                    case 9: address += c.U16(); break;
                    default:                                      // 7, 10, 11, 12 and unknown standard opcodes
                        for (int i = 0; i < opLengths[op]; i++) c.Uleb();
                        break;
                }
            }
            c.Pos = unitEnd;
        }

        private static void Emit(LineTable table, List<ushort> files, uint address, uint line, uint column,
                                 uint file, bool isStmt, bool end)
        {
            table.Rows.Add(new LineRow
            {
                Address = address,
                Line = line,
                Column = (ushort)Math.Min(column, ushort.MaxValue),
                File = file < files.Count ? files[(int)file] : (ushort)0,
                Flags = (byte)((isStmt ? LineRow.IsStmt : 0) | (end ? LineRow.EndSequence : 0)),
            });
        }

        private static ushort AddFile(LineTable table, List<string> dirs, string path, int dir)
        {
            string d = dir >= 0 && dir < dirs.Count ? dirs[dir] : "";
            string full = d.Length == 0 || path.StartsWith("/") ? path : d + "/" + path;
            int at = table.Files.IndexOf(full);
            if (at < 0) { at = table.Files.Count; table.Files.Add(full); }
            return (ushort)at;
        }

        // A DWARF 5 directory or file-name table: a list of (content type, form)
        // pairs, then that many fields per entry.
        private static void ReadEntries(ref Cursor c, bool wide, ReadOnlySpan<byte> lineStr,
                                        ReadOnlySpan<byte> str, Action<string, int> add)
        {
            int formatCount = c.U8();
            var types = new ulong[formatCount];
            var forms = new ulong[formatCount];
            for (int i = 0; i < formatCount; i++) { types[i] = c.Uleb(); forms[i] = c.Uleb(); }
            ulong count = c.Uleb();
            for (ulong n = 0; n < count; n++)
            {
                string path = "";
                int dir = 0;
                for (int i = 0; i < formatCount; i++)
                {
                    string s = null;
                    ulong v = 0;
                    switch (forms[i])
                    {
                        case 0x08: s = c.CString(); break;                              // DW_FORM_string
                        case 0x1f: s = StringAt(lineStr, c.Offset(wide)); break;        // DW_FORM_line_strp
                        case 0x0e: s = StringAt(str, c.Offset(wide)); break;            // DW_FORM_strp
                        case 0x0f: v = c.Uleb(); break;                                 // DW_FORM_udata
                        case 0x0b: v = c.U8(); break;                                   // DW_FORM_data1
                        case 0x05: v = c.U16(); break;                                  // DW_FORM_data2
                        case 0x06: v = c.U32(); break;                                  // DW_FORM_data4
                        case 0x07: v = c.U64(); break;                                  // DW_FORM_data8
                        case 0x1e: c.Pos += 16; break;                                  // DW_FORM_data16
                        case 0x09: c.Pos += (int)c.Uleb(); break;                       // DW_FORM_block
                        default: throw new FormatException($"unsupported form 0x{forms[i]:x} in a line table header");
                    }
                    if (types[i] == 1) path = s ?? "";                                  // DW_LNCT_path
                    else if (types[i] == 2) dir = (int)v;                               // DW_LNCT_directory_index
                }
                add(path, dir);
            }
        }
    }
}
