using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BasaltLauncher
{
    /// <summary>
    /// One row of a user table: the implicit rowid plus the decoded column
    /// values in table-column order. Values are string, long, double or null.
    /// </summary>
    internal sealed class CherryStudioRow
    {
        public long RowId;
        public List<object> Values;
    }

    internal sealed class CherryStudioTable
    {
        public string Name;
        public List<string> Columns;
        public long RootPage;
        public string Ddl;
        public List<CherryStudioIndex> Indexes = new List<CherryStudioIndex>();
    }

    // One index over a user table. ColumnIndexes are positions in the
    // table's Columns list; autoindexes (sql NULL in sqlite_master) get
    // their columns inferred from the table's PRIMARY KEY definition.
    internal sealed class CherryStudioIndex
    {
        public string Name;
        public string TableName;
        public long RootPage;
        public List<int> ColumnIndexes = new List<int>();
    }

    /// <summary>
    /// A minimal, dependency-free SQLite reader/writer tuned for the one job
    /// the console needs: locating and upserting the user_provider / user_model
    /// rows inside Cherry Studio's cherrystudio.sqlite while the app may still
    /// be running.
    ///
    /// Format facts verified byte-for-byte against a live Cherry Studio 2.x
    /// database, its WAL, and a node:sqlite control database:
    ///  - varints are 7-bit groups, most-significant group first; every byte
    ///    but the last carries the 0x80 continuation bit
    ///  - leaf-page cell pointer arrays start at page offset 8; interior-page
    ///    pointer arrays at offset 12 (page 1's header is 100 bytes)
    ///  - a record is stored inline when it fits the page's free space;
    ///    otherwise the first bytes that fit fill the contiguous free region,
    ///    followed by a 4-byte overflow page pointer and a page chain
    ///  - WAL: 32-byte header, checksum-chained frames (little-endian word
    ///    arithmetic over big-endian stored fields), salts per generation
    ///
    /// Scope on purpose: rowid tables, leaf-and-interior index maintenance
    /// without page splits, no WITHOUT ROWID tables, no encryption.
    /// </summary>
    internal sealed class CherryStudioDatabase : IDisposable
    {
        private const int LeafPageType = 0x0D;
        private const int InteriorTablePageType = 0x05;
        private const int IndexLeafPageType = 0x0A;
        private const int InteriorIndexPageType = 0x02;
        private const uint WalMagic = 0x377f0682;
        private const uint WalVersion = 3007000;

        private readonly string dbPath;
        private readonly string walPath;
        private readonly int pageSize;
        private readonly int reserve;
        private readonly int usable;
        private readonly FileStream dbStream;
        private readonly Dictionary<long, byte[]> pageCache =
            new Dictionary<long, byte[]>();
        private readonly HashSet<long> dirtyPages = new HashSet<long>();

        // WAL state. walBuffer holds the file contents up to the end of the
        // last frame whose checksum chain verified; later frames are stale or
        // torn and get overwritten on the next append.
        private byte[] walBuffer;
        private long walValidLength;
        private uint walSalt1;
        private uint walSalt2;
        private uint walCk1;
        private uint walCk2;
        private bool walExists;
        private readonly bool walMode;
        private readonly Dictionary<long, long> walPageOffsets =
            new Dictionary<long, long>();

        private long dbPageCount;   // page count recorded in the db header
        private long maxPageSeen;

        public CherryStudioDatabase(string path)
        {
            dbPath = path;
            walPath = path + "-wal";
            dbStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite);
            byte[] header = new byte[100];
            dbStream.Seek(0, SeekOrigin.Begin);
            ReadFully(dbStream, header, 100);
            if (Encoding.ASCII.GetString(header, 0, 16) != "SQLite format 3\0")
            {
                dbStream.Dispose();
                throw new InvalidDataException("不是有效的 SQLite 数据库文件。");
            }
            int pageSizeRaw = Be16(header, 16);
            pageSize = pageSizeRaw == 1 ? 65536 : pageSizeRaw;
            reserve = header[20];
            usable = pageSize - reserve;
            if (header[18] > 2 || header[19] > 2)
            {
                dbStream.Dispose();
                throw new InvalidDataException(
                    "数据库使用了不受支持的加密/日志模式。");
            }
            walMode = header[18] == 2;
            dbPageCount = Be32(header, 28);
            maxPageSeen = dbPageCount;
            LoadWal();
        }

        internal static bool DatabaseExists(string path)
        {
            return File.Exists(path);
        }

        // ------------------------------------------------------------------
        // WAL loading
        // ------------------------------------------------------------------

        private void LoadWal()
        {
            walPageOffsets.Clear();
            if (!File.Exists(walPath))
            {
                walExists = false;
                return;
            }
            byte[] all;
            using (var fs = new FileStream(walPath, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite))
            {
                all = new byte[fs.Length];
                ReadFully(fs, all, all.Length);
            }
            if (all.Length < 32)
            {
                walExists = false;
                return;
            }
            uint magic = Be32(all, 0);
            if (magic != WalMagic && magic != (WalMagic + 1))
            {
                walExists = false;
                return;
            }
            if (Be32(all, 8) != pageSize)
            {
                walExists = false;
                return;
            }
            walExists = true;
            walSalt1 = Be32(all, 16);
            walSalt2 = Be32(all, 20);
            // The header's own checksum covers its first 24 bytes and seeds
            // the first frame's checksum chain.
            uint[] seed = Checksum(all, 0, 24, null, 0, 0, 0, 0);
            walCk1 = seed[0];
            walCk2 = seed[1];
            if (Be32(all, 24) != walCk1 || Be32(all, 28) != walCk2)
            {
                // Header checksum mismatch: start a fresh generation over it.
                walBuffer = null;
                walValidLength = 0;
                return;
            }

            int frameSize = 24 + pageSize;
            long offset = 32;
            long maxPgno = 0;
            while (offset + frameSize <= all.Length)
            {
                uint pgno = Be32(all, (int)offset);
                if (Be32(all, (int)(offset + 8)) != walSalt1 ||
                    Be32(all, (int)(offset + 12)) != walSalt2)
                {
                    break;
                }
                uint[] computed = Checksum(all, (int)offset, 8, all,
                    (int)(offset + 24), pageSize, walCk1, walCk2);
                if (computed[0] != Be32(all, (int)(offset + 16)) ||
                    computed[1] != Be32(all, (int)(offset + 20)))
                {
                    break;
                }
                walCk1 = computed[0];
                walCk2 = computed[1];
                walPageOffsets[pgno] = offset + 24;
                if (pgno > maxPgno)
                {
                    maxPgno = pgno;
                }
                offset += frameSize;
            }
            walValidLength = offset;
            if (offset < all.Length)
            {
                byte[] trimmed = new byte[offset];
                Array.Copy(all, trimmed, offset);
                all = trimmed;
            }
            walBuffer = all;
            if (maxPgno > maxPageSeen)
            {
                maxPageSeen = maxPgno;
            }
        }

        // SQLite's WAL checksum: every 8-byte chunk is read as two
        // little-endian 32-bit words and mixed s0 += w0 + s1; s1 += w1 + s0,
        // chained across frames. Fields in the file are stored big-endian;
        // only the checksum arithmetic uses little-endian reads.
        private static uint[] Checksum(byte[] a, int aStart, int aLen,
            byte[] b, int bStart, int bLen, uint s0, uint s1)
        {
            for (int i = aStart; i + 8 <= aStart + aLen; i += 8)
            {
                s0 = (uint)((uint)s0 + Le32(a, i) + s1);
                s1 = (uint)((uint)s1 + Le32(a, i + 4) + s0);
            }
            if (b != null)
            {
                for (int i = bStart; i + 8 <= bStart + bLen; i += 8)
                {
                    s0 = (uint)((uint)s0 + Le32(b, i) + s1);
                    s1 = (uint)((uint)s1 + Le32(b, i + 4) + s0);
                }
            }
            return new uint[] { s0, s1 };
        }

        private static uint Be32(byte[] d, int i)
        {
            return (uint)((d[i] << 24) | (d[i + 1] << 16) |
                (d[i + 2] << 8) | d[i + 3]);
        }

        private static uint Le32(byte[] d, int i)
        {
            return (uint)((d[i]) | (d[i + 1] << 8) |
                (d[i + 2] << 16) | (d[i + 3] << 24));
        }

        private static int Be16(byte[] d, int i)
        {
            return (d[i] << 8) | d[i + 1];
        }

        // ------------------------------------------------------------------
        // Page access
        // ------------------------------------------------------------------

        private byte[] ReadPage(long pgno)
        {
            byte[] cached;
            if (pageCache.TryGetValue(pgno, out cached))
            {
                return cached;
            }
            byte[] page = new byte[pageSize];
            long walOffset;
            if (walMode && walPageOffsets.TryGetValue(pgno, out walOffset) &&
                walOffset + pageSize <= walBuffer.Length)
            {
                Array.Copy(walBuffer, walOffset, page, 0, pageSize);
            }
            else
            {
                long fileOffset = (pgno - 1) * pageSize;
                if (fileOffset >= dbStream.Length)
                {
                    throw new InvalidDataException(
                        "数据库页 " + pgno + " 超出文件范围。");
                }
                dbStream.Seek(fileOffset, SeekOrigin.Begin);
                ReadFully(dbStream, page, pageSize);
            }
            pageCache[pgno] = page;
            if (pgno > maxPageSeen)
            {
                maxPageSeen = pgno;
            }
            return page;
        }

        private static void ReadFully(Stream stream, byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int got = stream.Read(buffer, read, count - read);
                if (got <= 0)
                {
                    throw new EndOfStreamException();
                }
                read += got;
            }
        }

        private void MarkDirty(long pgno)
        {
            dirtyPages.Add(pgno);
        }

        private static int PointerBase(byte[] page, long pgno)
        {
            int header = pgno == 1 ? 100 : 0;
            return header + (page[header] == InteriorTablePageType ? 12 : 8);
        }

        // ------------------------------------------------------------------
        // Varints (7-bit groups, most significant first, 0x80 = continue)
        // ------------------------------------------------------------------

        internal static long ReadVarint(byte[] data, int offset, out int length)
        {
            long value = 0;
            int len = 0;
            while (len < 9)
            {
                byte b = data[offset + len];
                len++;
                // The low 7 bits of (value << 7) are always zero, so + is
                // equivalent to | and avoids a CS0675 sign warning.
                value = (value << 7) + (b & 0x7F);
                if ((b & 0x80) == 0)
                {
                    break;
                }
            }
            length = len;
            return value;
        }

        private static int ReadVarintLength(byte[] data, int offset)
        {
            int len;
            ReadVarint(data, offset, out len);
            return len;
        }

        internal static void WriteVarint(List<byte> output, long value)
        {
            var groups = new List<byte>();
            long v = value < 0 ? 0 : value; // negative: never needed here
            do
            {
                groups.Add((byte)(v & 0x7F));
                v >>= 7;
            }
            while (v != 0);
            groups.Reverse();
            for (int i = 0; i < groups.Count - 1; i++)
            {
                output.Add((byte)(groups[i] | 0x80));
            }
            output.Add(groups[groups.Count - 1]);
        }

        // ------------------------------------------------------------------
        // Schema and rows
        // ------------------------------------------------------------------

        internal List<CherryStudioTable> LoadTables(params string[] names)
        {
            var tables = new List<CherryStudioTable>();
            var indexRows = new List<CherryStudioRow>();
            foreach (CherryStudioRow row in ScanTree(1))
            {
                string type = row.Values.Count > 0 ? row.Values[0] as string : null;
                string name = row.Values.Count > 1 ? row.Values[1] as string : null;
                string sql = row.Values[row.Values.Count - 1] as string;
                long rootPage = 0;
                object rootValue = row.Values.Count >= 2
                    ? row.Values[row.Values.Count - 2] : null;
                if (rootValue is long || rootValue is int)
                {
                    rootPage = Convert.ToInt64(rootValue);
                }
                if (string.Equals(type, "index", StringComparison.OrdinalIgnoreCase)
                    && row.Values.Count > 2)
                {
                    // sqlite_master row for an index: keep name, table name,
                    // root page and DDL (null for autoindexes) for later.
                    var kept = new CherryStudioRow();
                    kept.Values = new List<object>
                    {
                        row.Values[1], row.Values[2], rootPage, sql,
                    };
                    indexRows.Add(kept);
                    continue;
                }
                if (!string.Equals(type, "table", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (string wanted in names)
                {
                    if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        var table = new CherryStudioTable();
                        table.Name = wanted;
                        table.RootPage = rootPage;
                        table.Ddl = sql;
                        table.Columns = ParseColumnNames(sql);
                        tables.Add(table);
                    }
                }
            }
            foreach (CherryStudioRow kept in indexRows)
            {
                string indexName = kept.Values[0] as string;
                string tableName = kept.Values[1] as string;
                long rootPage = kept.Values[2] is long ? (long)kept.Values[2] : 0;
                string indexSql = kept.Values[3] as string;
                foreach (CherryStudioTable table in tables)
                {
                    if (!string.Equals(table.Name, tableName,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var index = new CherryStudioIndex();
                    index.Name = indexName;
                    index.TableName = tableName;
                    index.RootPage = rootPage;
                    index.ColumnIndexes = indexSql != null
                        ? ParseIndexColumns(indexSql, table)
                        : ParsePrimaryKeyColumns(table);
                    table.Indexes.Add(index);
                }
            }
            return tables;
        }

        // Maps the column list of a CREATE INDEX statement onto positions in
        // the table's column list. Quoted identifiers, ASC/DESC and COLLATE
        // suffixes are tolerated.
        internal static List<int> ParseIndexColumns(string ddl,
            CherryStudioTable table)
        {
            var positions = new List<int>();
            if (string.IsNullOrEmpty(ddl))
            {
                return positions;
            }
            int open = ddl.LastIndexOf('(');
            if (open < 0)
            {
                return positions;
            }
            int close = ddl.IndexOf(')', open + 1);
            if (close < 0 || close <= open + 1)
            {
                return positions;
            }
            string body = ddl.Substring(open + 1, close - open - 1);
            foreach (string part in body.Split(','))
            {
                string column = ExtractIdentifier(part.Trim());
                if (column.Length == 0)
                {
                    continue;
                }
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    if (string.Equals(table.Columns[i], column,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        positions.Add(i);
                        break;
                    }
                }
            }
            return positions;
        }

        // Infers the columns of a PRIMARY KEY autoindex from the CREATE TABLE
        // statement: column-level "PRIMARY KEY" marks its own column; a
        // table-level "PRIMARY KEY (a, b)" contributes the listed columns.
        internal static List<int> ParsePrimaryKeyColumns(CherryStudioTable table)
        {
            var positions = new List<int>();
            string ddl = table.Ddl;
            if (string.IsNullOrEmpty(ddl))
            {
                return positions;
            }
            string upper = ddl.ToUpperInvariant();
            int marker = upper.IndexOf("PRIMARY KEY", StringComparison.Ordinal);
            while (marker >= 0)
            {
                int after = marker + "PRIMARY KEY".Length;
                while (after < ddl.Length && char.IsWhiteSpace(ddl[after]))
                {
                    after++;
                }
                if (after < ddl.Length && ddl[after] == '(')
                {
                    // Table-level constraint: parse the column list.
                    int close = ddl.IndexOf(')', after + 1);
                    if (close > after)
                    {
                        string body = ddl.Substring(after + 1, close - after - 1);
                        foreach (string part in body.Split(','))
                        {
                            AddColumnPosition(positions, table,
                                ExtractIdentifier(part.Trim()));
                        }
                    }
                }
                else
                {
                    // Column-level: the column is this definition's first
                    // identifier. Walk back to the start of the definition
                    // (the previous top-level comma or the opening paren).
                    int start = after;
                    while (start > 0)
                    {
                        char c = ddl[start - 1];
                        if (c == ',' || c == '(')
                        {
                            break;
                        }
                        start--;
                    }
                    AddColumnPosition(positions, table,
                        ExtractIdentifier(ddl.Substring(start, after - start)));
                }
                marker = upper.IndexOf("PRIMARY KEY", marker + 1);
            }
            return positions;
        }

        private static void AddColumnPosition(List<int> positions,
            CherryStudioTable table, string column)
        {
            if (column.Length == 0)
            {
                return;
            }
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (string.Equals(table.Columns[i], column,
                    StringComparison.OrdinalIgnoreCase))
                {
                    if (!positions.Contains(i))
                    {
                        positions.Add(i);
                    }
                    return;
                }
            }
        }

        // First identifier of a column-definition fragment: strips one layer
        // of quoting and any trailing ASC/DESC/COLLATE clauses.
        private static string ExtractIdentifier(string fragment)
        {
            string text = (fragment ?? "").Trim();
            if (text.Length == 0)
            {
                return "";
            }
            string first;
            if (text[0] == '`' || text[0] == '"' || text[0] == '[')
            {
                char closer = text[0] == '[' ? ']' : text[0];
                int end = text.IndexOf(closer, 1);
                if (end < 0)
                {
                    return "";
                }
                first = text.Substring(1, end - 1);
            }
            else
            {
                int space = 0;
                while (space < text.Length &&
                       (char.IsLetterOrDigit(text[space]) || text[space] == '_'))
                {
                    space++;
                }
                first = text.Substring(0, space);
            }
            return first;
        }

        // Extracts column names from a CREATE TABLE statement: the first
        // identifier of each top-level comma-separated column definition.
        // Table constraints (CONSTRAINT / FOREIGN KEY / PRIMARY / UNIQUE /
        // CHECK) are skipped.
        internal static List<string> ParseColumnNames(string ddl)
        {
            var columns = new List<string>();
            if (string.IsNullOrEmpty(ddl))
            {
                return columns;
            }
            int open = ddl.IndexOf('(');
            if (open < 0)
            {
                return columns;
            }
            int depth = 0;
            int start = open + 1;
            bool closed = false;
            for (int i = open; i < ddl.Length; i++)
            {
                char c = ddl[i];
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        // The last column definition ends here.
                        AddColumnName(columns, ddl.Substring(start, i - start));
                        closed = true;
                        break;
                    }
                }
                else if (c == ',' && depth == 1)
                {
                    AddColumnName(columns, ddl.Substring(start, i - start));
                    start = i + 1;
                }
            }
            if (!closed && start < ddl.Length)
            {
                string tail = ddl.Substring(start);
                int close = tail.IndexOf(')');
                if (close >= 0)
                {
                    AddColumnName(columns, tail.Substring(0, close));
                }
            }
            return columns;
        }

        private static void AddColumnName(List<string> columns, string definition)
        {
            string text = (definition ?? "").Trim();
            if (text.Length == 0)
            {
                return;
            }
            string first;
            if (text[0] == '`' || text[0] == '"' || text[0] == '[')
            {
                char closer = text[0] == '[' ? ']' : text[0];
                int end = text.IndexOf(closer, 1);
                if (end < 0)
                {
                    return;
                }
                first = text.Substring(1, end - 1);
            }
            else
            {
                int space = 0;
                while (space < text.Length &&
                       (char.IsLetterOrDigit(text[space]) || text[space] == '_'))
                {
                    space++;
                }
                first = text.Substring(0, space);
            }
            if (first.Length == 0)
            {
                return;
            }
            string upper = first.ToUpperInvariant();
            if (upper == "CONSTRAINT" || upper == "FOREIGN" ||
                upper == "PRIMARY" || upper == "UNIQUE" || upper == "CHECK")
            {
                return;
            }
            columns.Add(first);
        }

        // ------------------------------------------------------------------
        // Tree scan and cell payloads
        // ------------------------------------------------------------------

        private List<CherryStudioRow> ScanTree(long rootPage)
        {
            var rows = new List<CherryStudioRow>();
            ScanNode(rootPage, rows);
            return rows;
        }

        private void ScanNode(long pgno, List<CherryStudioRow> rows)
        {
            byte[] page = ReadPage(pgno);
            int header = pgno == 1 ? 100 : 0;
            int type = page[header];
            int ncells = Be16(page, header + 3);
            int ptrBase = header + (type == InteriorTablePageType ? 12 : 8);
            if (type == InteriorTablePageType)
            {
                for (int i = 0; i < ncells; i++)
                {
                    int cellOffset = Be16(page, ptrBase + 2 * i);
                    long child = Be32(page, cellOffset);
                    ScanNode(child, rows);
                }
                // The rightmost pointer (offset 8..11) leads to the subtree
                // holding keys above every cell key on this page.
                long rightmost = Be32(page, header + 8);
                if (rightmost != 0)
                {
                    ScanNode(rightmost, rows);
                }
                return;
            }
            if (type != LeafPageType)
            {
                return;
            }
            for (int i = 0; i < ncells; i++)
            {
                int cellOff = Be16(page, ptrBase + 2 * i);
                int plenLen;
                long plen = ReadVarint(page, cellOff, out plenLen);
                int ridLen;
                long rowid = ReadVarint(page, cellOff + plenLen, out ridLen);
                byte[] record = ReadPayload(page, pgno, cellOff, plen);
                var row = new CherryStudioRow();
                row.RowId = rowid;
                row.Values = DecodeRecord(record);
                rows.Add(row);
            }
        }

        // Reads a cell's record. A record stored inline occupies
        // [dataStart, dataStart + plen). An overflowed record stores the
        // bytes that fit in its free region, then a 4-byte page pointer and
        // a chain of overflow pages holding the remainder.
        private byte[] ReadPayload(byte[] page, long pgno, int cellOff,
            long plen)
        {
            int header = pgno == 1 ? 100 : 0;
            int plenLen = ReadVarintLength(page, cellOff);
            int ridLen = ReadVarintLength(page, cellOff + plenLen);
            int dataStart = cellOff + plenLen + ridLen;

            if (dataStart + plen <= usable && RecordLooksConsistent(page,
                dataStart, plen))
            {
                byte[] inline = new byte[plen];
                Array.Copy(page, dataStart, inline, 0, (int)plen);
                return inline;
            }

            // Overflow: the local prefix fills the contiguous free region
            // that contained this cell. Candidate region ends: every cell
            // pointer above this cell, every freeblock start above it, and
            // the end of the usable area.
            List<int> bounds = RegionBoundaries(page, header, cellOff);
            foreach (int boundary in bounds)
            {
                int local = boundary - dataStart - 4;
                if (local <= 0 || local >= plen)
                {
                    continue;
                }
                long nextPg = Be32(page, dataStart + local);
                if (nextPg < 1)
                {
                    continue;
                }
                byte[] record = TryReadOverflowChain(page, dataStart, local,
                    plen, nextPg);
                if (record != null)
                {
                    return record;
                }
            }
            throw new InvalidDataException(
                "无法解析 overflow 记录 pg=" + pgno + " cell=" + cellOff +
                " plen=" + plen + " ds=" + dataStart +
                " bounds=" + string.Join(",",
                    bounds.ConvertAll(delegate(int b)
                    {
                        return b.ToString();
                    }).ToArray()));
        }

        // Offsets (ascending) that could bound the free region containing
        // the cell at cellOff: other cell starts, freeblock starts, and the
        // end of the usable area.
        private List<int> RegionBoundaries(byte[] page, int header,
            int cellOff)
        {
            var boundaries = new List<int>();
            int ncells = Be16(page, header + 3);
            int ptrBase = header + (page[header] == InteriorTablePageType
                ? 12 : 8);
            for (int i = 0; i < ncells; i++)
            {
                int other = Be16(page, ptrBase + 2 * i);
                if (other > cellOff)
                {
                    boundaries.Add(other);
                }
            }
            int freeblock = Be16(page, header + 1);
            int guard = 0;
            while (freeblock != 0 && guard++ < 64)
            {
                if (freeblock > cellOff)
                {
                    boundaries.Add(freeblock);
                }
                freeblock = Be16(page, freeblock);
            }
            boundaries.Add(usable);
            boundaries.Sort();
            return boundaries;
        }

        private byte[] TryReadOverflowChain(byte[] page, int dataStart,
            int local, long plen, long firstPg)
        {
            var record = new List<byte>();
            for (int i = 0; i < local; i++)
            {
                record.Add(page[dataStart + i]);
            }
            long pg = firstPg;
            int hops = 0;
            while (pg != 0 && record.Count < plen && hops++ < 16)
            {
                byte[] overflow;
                try
                {
                    overflow = ReadPage(pg);
                }
                catch (InvalidDataException)
                {
                    return null;
                }
                int take = (int)Math.Min(plen - record.Count, usable - 4);
                for (int i = 0; i < take; i++)
                {
                    record.Add(overflow[4 + i]);
                }
                pg = Be32(overflow, 0);
            }
            return record.Count == plen ? record.ToArray() : null;
        }

        // Cheap validation that a candidate inline record really parses:
        // the header must fit, every serial type must fit the header, and
        // the field sizes must sum to exactly plen.
        private static bool RecordLooksConsistent(byte[] page, int dataStart,
            long plen)
        {
            try
            {
                int headerSize;
                int sizeLen;
                headerSize = (int)ReadVarint(page, dataStart, out sizeLen);
                if (headerSize <= sizeLen || headerSize > plen)
                {
                    return false;
                }
                int pos = dataStart + sizeLen;
                long total = headerSize;
                while (pos < dataStart + headerSize)
                {
                    int len;
                    long type = ReadVarint(page, pos, out len);
                    pos += len;
                    total += SerialSize(type);
                }
                return pos <= dataStart + plen && total == plen;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int SerialSize(long type)
        {
            if (type == 0 || type == 8 || type == 9)
            {
                return 0;
            }
            if (type == 1)
            {
                return 1;
            }
            if (type == 2)
            {
                return 2;
            }
            if (type == 3)
            {
                return 3;
            }
            if (type == 4)
            {
                return 4;
            }
            if (type == 5)
            {
                return 6;
            }
            if (type == 6 || type == 7)
            {
                return 8;
            }
            if (type < 12)
            {
                return -1;
            }
            return (int)((type - 12) / 2);
        }

        // ------------------------------------------------------------------
        // Record codec
        // ------------------------------------------------------------------

        internal static List<object> DecodeRecord(byte[] record)
        {
            var values = new List<object>();
            int headerSize;
            int sizeLen;
            headerSize = (int)ReadVarint(record, 0, out sizeLen);
            int pos = sizeLen;
            var types = new List<long>();
            while (pos < headerSize)
            {
                int len;
                long type = ReadVarint(record, pos, out len);
                types.Add(type);
                pos += len;
            }
            int data = pos;
            foreach (long type in types)
            {
                if (type == 0)
                {
                    values.Add(null);
                    continue;
                }
                if (type == 8)
                {
                    values.Add(0L);
                    continue;
                }
                if (type == 9)
                {
                    values.Add(1L);
                    continue;
                }
                if (type == 1)
                {
                    values.Add(record[data] > 127
                        ? (long)record[data] - 256 : record[data]);
                    data += 1;
                    continue;
                }
                if (type == 2)
                {
                    int v16 = Be16(record, data);
                    values.Add(v16 > 32767 ? v16 - 65536 : v16);
                    data += 2;
                    continue;
                }
                if (type == 3)
                {
                    int v = (record[data] << 16) | (record[data + 1] << 8) |
                        record[data + 2];
                    values.Add((long)v);
                    data += 3;
                    continue;
                }
                if (type == 4)
                {
                    values.Add((long)(int)Be32(record, data));
                    data += 4;
                    continue;
                }
                if (type == 5)
                {
                    long v = 0;
                    for (int i = 0; i < 6; i++)
                    {
                        v = (v << 8) | record[data + i];
                    }
                    if ((v & (1L << 47)) != 0)
                    {
                        v |= -1L << 48;
                    }
                    values.Add(v);
                    data += 6;
                    continue;
                }
                if (type == 6)
                {
                    long v = 0;
                    for (int i = 0; i < 8; i++)
                    {
                        v = (v << 8) | record[data + i];
                    }
                    values.Add(v);
                    data += 8;
                    continue;
                }
                if (type == 7)
                {
                    long bits = 0;
                    for (int i = 0; i < 8; i++)
                    {
                        bits = (bits << 8) | record[data + i];
                    }
                    byte[] doubleBytes = BitConverter.GetBytes(bits);
                    values.Add(BitConverter.ToDouble(doubleBytes, 0));
                    data += 8;
                    continue;
                }
                int length = (int)((type - 13) / 2);
                byte[] raw = new byte[length];
                Array.Copy(record, data, raw, 0, length);
                data += length;
                if (type % 2 == 0)
                {
                    values.Add(raw);
                }
                else
                {
                    values.Add(Encoding.UTF8.GetString(raw));
                }
            }
            return values;
        }

        // Encodes column values (string / long / double / null / byte[]) in
        // the given order into a SQLite record.
        internal static byte[] EncodeRecord(List<object> values)
        {
            var typeVarints = new List<List<byte>>();
            var data = new MemoryStream();
            foreach (object value in values)
            {
                if (value == null)
                {
                    typeVarints.Add(SimpleVarint(0));
                    continue;
                }
                string text = value as string;
                if (text != null)
                {
                    byte[] raw = Encoding.UTF8.GetBytes(text);
                    typeVarints.Add(SimpleVarint(raw.Length * 2L + 13));
                    data.Write(raw, 0, raw.Length);
                    continue;
                }
                byte[] blob = value as byte[];
                if (blob != null)
                {
                    typeVarints.Add(SimpleVarint(blob.Length * 2L + 12));
                    data.Write(blob, 0, blob.Length);
                    continue;
                }
                if (value is double || value is float)
                {
                    typeVarints.Add(SimpleVarint(7));
                    long bits = BitConverter.ToInt64(
                        BitConverter.GetBytes(Convert.ToDouble(value)), 0);
                    for (int i = 7; i >= 0; i--)
                    {
                        data.WriteByte((byte)((bits >> (8 * i)) & 0xFF));
                    }
                    continue;
                }
                long number = Convert.ToInt64(value);
                long serial = IntegerSerial(number);
                typeVarints.Add(SimpleVarint(serial));
                WriteIntegerData(data, number, serial);
            }
            int typeBytes = 0;
            foreach (List<byte> v in typeVarints)
            {
                typeBytes += v.Count;
            }
            // The header size includes its own varint; iterate until the
            // size varint's length is stable.
            int sizeLen = 1;
            for (;;)
            {
                int candidate = SimpleVarint(typeBytes + sizeLen).Count;
                if (candidate == sizeLen)
                {
                    break;
                }
                sizeLen = candidate;
            }
            var record = new List<byte>();
            record.AddRange(SimpleVarint(typeBytes + sizeLen));
            foreach (List<byte> v in typeVarints)
            {
                record.AddRange(v);
            }
            record.AddRange(data.ToArray());
            return record.ToArray();
        }

        private static List<byte> SimpleVarint(long value)
        {
            var output = new List<byte>();
            WriteVarint(output, value);
            return output;
        }

        private static long IntegerSerial(long value)
        {
            if (value == 0)
            {
                return 8;
            }
            if (value == 1)
            {
                return 9;
            }
            if (value >= -128 && value <= 127)
            {
                return 1;
            }
            if (value >= short.MinValue && value <= short.MaxValue)
            {
                return 2;
            }
            if (value >= -8388608 && value <= 8388607)
            {
                return 3;
            }
            if (value >= int.MinValue && value <= int.MaxValue)
            {
                return 4;
            }
            if (value >= -(1L << 47) && value < (1L << 47))
            {
                return 5;
            }
            return 6;
        }

        private static void WriteIntegerData(MemoryStream data, long value,
            long serial)
        {
            if (serial == 8 || serial == 9)
            {
                return;
            }
            int bytes = serial == 1 ? 1 : serial == 2 ? 2 : serial == 3 ? 3 :
                serial == 4 ? 4 : serial == 5 ? 6 : 8;
            for (int i = bytes - 1; i >= 0; i--)
            {
                data.WriteByte((byte)((value >> (8 * i)) & 0xFF));
            }
        }

        // ------------------------------------------------------------------
        // Mutation
        // ------------------------------------------------------------------

        internal CherryStudioRow FindRow(CherryStudioTable table,
            Func<CherryStudioRow, bool> predicate)
        {
            foreach (CherryStudioRow row in ScanTree(table.RootPage))
            {
                if (predicate(row))
                {
                    return row;
                }
            }
            return null;
        }

        internal List<CherryStudioRow> Scan(CherryStudioTable table)
        {
            return ScanTree(table.RootPage);
        }

        internal int ColumnIndex(CherryStudioTable table, string column)
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (string.Equals(table.Columns[i], column,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            throw new InvalidOperationException(
                "表 " + table.Name + " 没有列 " + column + "。");
        }

        // Snapshot of one existing cell's exact on-page bytes (varints plus
        // inline payload, or local prefix plus overflow pointer).
        private sealed class CellSnapshot
        {
            public byte[] Raw;
            public bool Overflow;
            public long OverflowHead;
        }

        private CellSnapshot SnapshotCell(byte[] page, int header, int cellOff)
        {
            int plenLen;
            long plen = ReadVarint(page, cellOff, out plenLen);
            int ridLen;
            ReadVarint(page, cellOff + plenLen, out ridLen);
            int dataStart = cellOff + plenLen + ridLen;
            // The free region containing this cell ends at the first
            // structure above it: the next cell, a freeblock, or the end of
            // the usable area. The payload must fit inside that region; when
            // it does not, the cell keeps a local prefix plus a 4-byte
            // overflow page pointer. (Checking against `usable` alone is not
            // enough: a cell low on the page can overlap cells above it even
            // while dataStart + plen stays within the page.)
            int regionEnd = usable;
            foreach (int boundary in RegionBoundaries(page, header,
                cellOff))
            {
                if (boundary > dataStart && boundary < regionEnd)
                {
                    regionEnd = boundary;
                }
            }
            int localSize = 0;
            int extra = 0;
            long overflowHead = 0;
            if (dataStart + plen <= regionEnd)
            {
                localSize = (int)plen;
            }
            else
            {
                int local = regionEnd - dataStart - 4;
                if (local <= 0 || local >= plen)
                {
                    throw new InvalidOperationException(
                        "无法快照 overflow 单元格。");
                }
                localSize = local;
                extra = 4;
                overflowHead = Be32(page, dataStart + local);
            }
            var raw = new byte[plenLen + ridLen + localSize + extra];
            Array.Copy(page, cellOff, raw, 0, raw.Length);
            return new CellSnapshot
            {
                Raw = raw,
                Overflow = extra == 4,
                OverflowHead = overflowHead,
            };
        }

        // Replaces the row's values and rewrites its leaf page.
        internal void UpdateRow(CherryStudioTable table, long rowId,
            List<object> newValues)
        {
            byte[] record = EncodeRecord(newValues);
            long leafPage;
            int cellIndex;
            LocateCell(table.RootPage, rowId, out leafPage, out cellIndex);
            byte[] page = ReadPage(leafPage);
            int header = leafPage == 1 ? 100 : 0;
            int ncells = Be16(page, header + 3);
            int ptrBase = header + 8;
            int ptrEnd = ptrBase + 2 * ncells;

            var snapshots = new List<CellSnapshot>();
            for (int i = 0; i < ncells; i++)
            {
                int cellOff = Be16(page, ptrBase + 2 * i);
                snapshots.Add(SnapshotCell(page, header, cellOff));
            }

            int sumOther = 0;
            for (int i = 0; i < ncells; i++)
            {
                if (i != cellIndex)
                {
                    sumOther += snapshots[i].Raw.Length;
                }
            }

            var cellVarints = new List<byte>();
            WriteVarint(cellVarints, record.Length);
            WriteVarint(cellVarints, rowId);

            byte[] updated = new byte[pageSize];
            Array.Copy(page, updated, pageSize);

            if (ptrEnd + sumOther + cellVarints.Count + record.Length <=
                usable)
            {
                // All cells inline; pack downward from the end of the page,
                // keeping the original pointer order.
                int cursor = usable;
                for (int i = 0; i < ncells; i++)
                {
                    byte[] raw = i == cellIndex
                        ? Concat(cellVarints.ToArray(), record)
                        : snapshots[i].Raw;
                    cursor -= raw.Length;
                    Array.Copy(raw, 0, updated, cursor, raw.Length);
                    updated[ptrBase + 2 * i] = (byte)(cursor >> 8);
                    updated[ptrBase + 2 * i + 1] = (byte)(cursor & 0xFF);
                }
                for (int i = ptrEnd; i < cursor; i++)
                {
                    updated[i] = 0;
                }
                updated[header + 1] = 0;
                updated[header + 2] = 0; // no freeblocks
                updated[header + 5] = (byte)(cursor >> 8);
                updated[header + 6] = (byte)(cursor & 0xFF);
            }
            else
            {
                // Overflow: the updated cell moves to the bottom of the page
                // and fills the contiguous region up to the lowest other
                // cell with its local prefix + 4-byte overflow pointer.
                int regionEnd = usable - sumOther;
                int local = regionEnd - ptrEnd - cellVarints.Count - 4;
                if (local <= 0 || local >= record.Length)
                {
                    throw new InvalidOperationException(
                        "Cherry Studio 数据库页空间不足,请先关闭 Cherry Studio 后重试。");
                }
                long firstOverflow = AllocateOverflowChain(record, local);

                int cursor = usable;
                var offsets = new int[ncells];
                for (int i = 0; i < ncells; i++)
                {
                    if (i == cellIndex)
                    {
                        offsets[i] = ptrEnd;
                        continue;
                    }
                    cursor -= snapshots[i].Raw.Length;
                    offsets[i] = cursor;
                }
                for (int i = 0; i < ncells; i++)
                {
                    updated[ptrBase + 2 * i] = (byte)(offsets[i] >> 8);
                    updated[ptrBase + 2 * i + 1] = (byte)(offsets[i] & 0xFF);
                }
                for (int i = 0; i < ncells; i++)
                {
                    if (i == cellIndex)
                    {
                        continue;
                    }
                    Array.Copy(snapshots[i].Raw, 0, updated, offsets[i],
                        snapshots[i].Raw.Length);
                }
                int pos = ptrEnd;
                foreach (byte b in cellVarints)
                {
                    updated[pos++] = b;
                }
                for (int i = 0; i < local; i++)
                {
                    updated[pos++] = record[i];
                }
                WriteUInt32At(updated, pos, (uint)firstOverflow);
                updated[header + 1] = 0;
                updated[header + 2] = 0;
                updated[header + 5] = (byte)(ptrEnd >> 8);
                updated[header + 6] = (byte)(ptrEnd & 0xFF);
            }
            pageCache[leafPage] = updated;
            MarkDirty(leafPage);
            foreach (CherryStudioIndex index in table.Indexes)
            {
                if (index.ColumnIndexes.Count == 0)
                {
                    continue;
                }
                // Re-key the row in every index: drop the old entry (found by
                // rowid) and insert the new one. No-op overall when no indexed
                // column changed.
                IndexDeleteByRowId(index, rowId);
                IndexInsertEntry(table, index, newValues, rowId);
            }
            // The replaced cell's old overflow pages (if any) go back to the
            // freelist; the new chain, if any, was allocated above.
            if (snapshots[cellIndex].Overflow)
            {
                FreeOverflowChain(snapshots[cellIndex].OverflowHead);
            }
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var result = new byte[a.Length + b.Length];
            Array.Copy(a, 0, result, 0, a.Length);
            Array.Copy(b, 0, result, a.Length, b.Length);
            return result;
        }

        // Writes the overflow tail of an oversized record into fresh pages
        // allocated past the current end of the database.
        private long AllocateOverflowChain(byte[] record, int local)
        {
            int remaining = record.Length - local;
            int capacity = usable - 4;
            int pageCount = (remaining + capacity - 1) / capacity;
            if (pageCount <= 0)
            {
                pageCount = 1;
            }
            // Reuse pages from the freelist first; allocate fresh pages past
            // the end of the database for whatever remains.
            var pgno = new List<long>();
            while (pgno.Count < pageCount)
            {
                long reused = PopFreelistPage();
                if (reused <= 0)
                {
                    break;
                }
                pgno.Add(reused);
            }
            if (pgno.Count < pageCount)
            {
                long start = Math.Max(dbPageCount, maxPageSeen) + 1;
                int fresh = 0;
                while (pgno.Count < pageCount)
                {
                    pgno.Add(start + fresh);
                    fresh++;
                }
                if (start + fresh - 1 > maxPageSeen)
                {
                    maxPageSeen = start + fresh - 1;
                }
            }
            for (int i = 0; i < pgno.Count; i++)
            {
                byte[] page = new byte[pageSize];
                int take = Math.Min(remaining, capacity);
                int offset = local + i * capacity;
                Array.Copy(record, offset, page, 4, take);
                remaining -= take;
                pageCache[pgno[i]] = page;
                MarkDirty(pgno[i]);
            }
            // Fix the "next page" pointers: page i points to page i+1, the
            // last points to 0.
            for (int i = 0; i < pgno.Count; i++)
            {
                byte[] page = pageCache[pgno[i]];
                WriteUInt32At(page, 0,
                    i == pgno.Count - 1 ? 0 : (uint)pgno[i + 1]);
                pageCache[pgno[i]] = page;
            }
            return pgno[0];
        }

        // Allocates one fresh page beyond the current end of the database.
        private long AllocatePage()
        {
            long pgno = Math.Max(dbPageCount, maxPageSeen) + 1;
            pageCache[pgno] = new byte[pageSize];
            MarkDirty(pgno);
            if (pgno > maxPageSeen)
            {
                maxPageSeen = pgno;
            }
            return pgno;
        }

        // Releases an overflow page chain: every page in the chain returns to
        // the freelist so later writes reuse it and integrity_check does not
        // report "never used" pages.
        private void FreeOverflowChain(long head)
        {
            long pgno = head;
            while (pgno != 0)
            {
                byte[] page = ReadPage(pgno);
                long next = Be32(page, 0);
                FreePage(pgno);
                pgno = next;
            }
        }

        // Freelist trunk page layout (verified against a node:sqlite
        // control): offset 0 = 4-byte big-endian pointer to the next trunk
        // page (0 = none), offset 4 = 4-byte big-endian count of the free
        // page entries stored on this page, then that many 4-byte
        // big-endian page numbers starting at offset 8. The page 1 header
        // counts the trunk pages themselves among the free pages: total =
        // number of trunks + sum of per-trunk entry counts.
        private const int FreelistHeaderSize = 8;

        private int FreelistCapacity()
        {
            return (pageSize - FreelistHeaderSize) / 4;
        }

        // Adds one page to the freelist.
        private void FreePage(long pgno)
        {
            byte[] headerPage = ReadPage(1);
            long trunk = Be32(headerPage, 32);
            long count = Be32(headerPage, 36);
            if (trunk == 0)
            {
                trunk = AllocatePage();
                // A fresh trunk: no next trunk, no entries yet. The trunk
                // page itself counts as a free page in the header count.
                byte[] freshTrunk = new byte[pageSize];
                pageCache[trunk] = freshTrunk;
                MarkDirty(trunk);
                WriteUInt32At(headerPage, 32, (uint)trunk);
                pageCache[1] = headerPage;
                MarkDirty(1);
                count = 1;
            }
            byte[] trunkPage = ReadPage(trunk);
            int num = (int)Be32(trunkPage, 4);
            int capacity = FreelistCapacity();
            if (num < capacity)
            {
                WriteUInt32At(trunkPage, 8 + 4 * num, (uint)pgno);
                WriteUInt32At(trunkPage, 4, (uint)(num + 1));
                pageCache[trunk] = trunkPage;
                MarkDirty(trunk);
                count++;
            }
            else
            {
                // The first trunk is full: chain a fresh trunk holding pgno.
                long nextTrunk = AllocatePage();
                byte[] nextPage = new byte[pageSize];
                WriteUInt32At(nextPage, 4, 1);
                WriteUInt32At(nextPage, 8, (uint)pgno);
                pageCache[nextTrunk] = nextPage;
                MarkDirty(nextTrunk);
                WriteUInt32At(trunkPage, 0, (uint)nextTrunk);
                pageCache[trunk] = trunkPage;
                MarkDirty(trunk);
                count += 2; // the new trunk counts itself, plus pgno
            }
            headerPage = ReadPage(1);
            WriteUInt32At(headerPage, 36, (uint)count);
            pageCache[1] = headerPage;
            MarkDirty(1);
        }

        // Removes and returns the first free page from the freelist, or 0
        // when empty. Entries come off the front of the first trunk; when a
        // trunk runs out while pages remain on chained trunks, the next
        // trunk is promoted. A trunk with no entries left hands out itself
        // as the last free page.
        private long PopFreelistPage()
        {
            byte[] headerPage = ReadPage(1);
            long trunk = Be32(headerPage, 32);
            long count = Be32(headerPage, 36);
            if (trunk == 0 || count == 0)
            {
                return 0;
            }
            byte[] page = ReadPage(trunk);
            int num = (int)Be32(page, 4);
            if (num > 0)
            {
                long pgno = Be32(page, 8);
                if (num > 1)
                {
                    Array.Copy(page, 12, page, 8, 4 * (num - 1));
                }
                WriteUInt32At(page, 4, (uint)(num - 1));
                pageCache[trunk] = page;
                MarkDirty(trunk);
                count--;
                if (num - 1 == 0 && count > 0)
                {
                    long nextTrunk = Be32(page, 0);
                    if (nextTrunk != 0)
                    {
                        WriteUInt32At(headerPage, 32, (uint)nextTrunk);
                    }
                }
                WriteUInt32At(headerPage, 36, (uint)count);
                pageCache[1] = headerPage;
                MarkDirty(1);
                return pgno;
            }
            // No entries left: the trunk page itself is the free page.
            WriteUInt32At(headerPage, 32, 0);
            WriteUInt32At(headerPage, 36, 0);
            pageCache[1] = headerPage;
            MarkDirty(1);
            return trunk;
        }

        private static void WriteUInt32At(byte[] page, int offset, uint value)
        {
            page[offset] = (byte)(value >> 24);
            page[offset + 1] = (byte)(value >> 16);
            page[offset + 2] = (byte)(value >> 8);
            page[offset + 3] = (byte)value;
        }

        // Locates the leaf page and cell index holding a rowid.
        private void LocateCell(long pgno, long rowId, out long leafPage,
            out int cellIndex)
        {
            byte[] page = ReadPage(pgno);
            int header = pgno == 1 ? 100 : 0;
            int type = page[header];
            int ncells = Be16(page, header + 3);
            int ptrBase = header + (type == InteriorTablePageType ? 12 : 8);
            if (type == InteriorTablePageType)
            {
                // Cell keys bound the rowid ranges of their child subtrees:
                // rowId <= key descends into that cell's child; rowIds above
                // every key descend into the rightmost pointer.
                for (int i = 0; i < ncells; i++)
                {
                    int cellOffset = Be16(page, ptrBase + 2 * i);
                    int keyLen;
                    long key = ReadVarint(page, cellOffset + 4, out keyLen);
                    if (rowId <= key)
                    {
                        long child = Be32(page, cellOffset);
                        long found;
                        int foundIndex;
                        if (TryLocate(child, rowId, out found, out foundIndex))
                        {
                            leafPage = found;
                            cellIndex = foundIndex;
                            return;
                        }
                    }
                }
                long rightmost = Be32(page, header + 8);
                if (rightmost != 0)
                {
                    long found;
                    int foundIndex;
                    if (TryLocate(rightmost, rowId, out found, out foundIndex))
                    {
                        leafPage = found;
                        cellIndex = foundIndex;
                        return;
                    }
                }
                throw new InvalidOperationException(
                    "找不到行 " + rowId + " 所在的页。");
            }
            for (int i = 0; i < ncells; i++)
            {
                int cellOff = Be16(page, ptrBase + 2 * i);
                int plenLen;
                ReadVarint(page, cellOff, out plenLen);
                int ridLen;
                long rid = ReadVarint(page, cellOff + plenLen, out ridLen);
                if (rid == rowId)
                {
                    leafPage = pgno;
                    cellIndex = i;
                    return;
                }
            }
            throw new InvalidOperationException(
                "找不到行 " + rowId + " 所在的页。");
        }

        private bool TryLocate(long pgno, long rowId, out long leafPage,
            out int cellIndex)
        {
            try
            {
                LocateCell(pgno, rowId, out leafPage, out cellIndex);
                return true;
            }
            catch (InvalidOperationException)
            {
                leafPage = 0;
                cellIndex = -1;
                return false;
            }
        }

        // Appends a new row to the table's rightmost leaf page.
        internal long InsertRow(CherryStudioTable table, List<object> values)
        {
            byte[] record = EncodeRecord(values);
            long maxRowId = 0;
            foreach (CherryStudioRow row in Scan(table))
            {
                if (row.RowId > maxRowId)
                {
                    maxRowId = row.RowId;
                }
            }
            long rowId = maxRowId + 1;

            long leaf = RightmostLeaf(table.RootPage);
            byte[] page = ReadPage(leaf);
            int header = leaf == 1 ? 100 : 0;
            int ncells = Be16(page, header + 3);
            int ptrBase = header + 8;
            int ptrEnd = ptrBase + 2 * (ncells + 1);
            int contentStart = Be16(page, header + 5);

            var cellVarints = new List<byte>();
            WriteVarint(cellVarints, record.Length);
            WriteVarint(cellVarints, rowId);

            int newStart = contentStart - cellVarints.Count - record.Length;
            if (newStart >= ptrEnd)
            {
                // Inline append at the bottom of the free area.
                int pos = newStart;
                foreach (byte b in cellVarints)
                {
                    page[pos++] = b;
                }
                foreach (byte b in record)
                {
                    page[pos++] = b;
                }
                page[ptrBase + 2 * ncells] = (byte)(newStart >> 8);
                page[ptrBase + 2 * ncells + 1] = (byte)(newStart & 0xFF);
                page[header + 3] = (byte)((ncells + 1) >> 8);
                page[header + 3 + 1] = (byte)((ncells + 1) & 0xFF);
                page[header + 5] = (byte)(newStart >> 8);
                page[header + 5 + 1] = (byte)(newStart & 0xFF);
            }
            else
            {
                // Overflow: fill the free region [ptrEnd, contentStart).
                int regionLen = contentStart - ptrEnd;
                int local = regionLen - cellVarints.Count - 4;
                if (local <= 0 || local >= record.Length)
                {
                    throw new InvalidOperationException(
                        "Cherry Studio 数据库页空间不足,请先关闭 Cherry Studio 后重试。");
                }
                long firstOverflow = AllocateOverflowChain(record, local);
                int pos = ptrEnd;
                foreach (byte b in cellVarints)
                {
                    page[pos++] = b;
                }
                for (int i = 0; i < local; i++)
                {
                    page[pos++] = record[i];
                }
                WriteUInt32At(page, pos, (uint)firstOverflow);
                page[ptrBase + 2 * ncells] = (byte)(ptrEnd >> 8);
                page[ptrBase + 2 * ncells + 1] = (byte)(ptrEnd & 0xFF);
                page[header + 3] = (byte)((ncells + 1) >> 8);
                page[header + 3 + 1] = (byte)((ncells + 1) & 0xFF);
                page[header + 5] = (byte)(ptrEnd >> 8);
                page[header + 5 + 1] = (byte)(ptrEnd & 0xFF);
            }
            pageCache[leaf] = page;
            MarkDirty(leaf);
            foreach (CherryStudioIndex index in table.Indexes)
            {
                IndexInsertEntry(table, index, values, rowId);
            }
            return rowId;
        }

        private long RightmostLeaf(long pgno)
        {
            byte[] page = ReadPage(pgno);
            int header = pgno == 1 ? 100 : 0;
            int type = page[header];
            if (type != InteriorTablePageType)
            {
                return pgno;
            }
            long rightmost = Be32(page, header + 8);
            if (rightmost == 0)
            {
                int ncells = Be16(page, header + 3);
                if (ncells == 0)
                {
                    return pgno;
                }
                int cellOffset = Be16(page, header + 12 + 2 * (ncells - 1));
                rightmost = Be32(page, cellOffset);
            }
            return RightmostLeaf(rightmost);
        }

        internal void DeleteRow(CherryStudioTable table, long rowId)
        {
            long leafPage;
            int cellIndex;
            LocateCell(table.RootPage, rowId, out leafPage, out cellIndex);
            byte[] page = ReadPage(leafPage);
            int header = leafPage == 1 ? 100 : 0;
            int ncells = Be16(page, header + 3);
            int ptrBase = header + 8;
            int ptrEnd = ptrBase + 2 * ncells;

            var kept = new List<CellSnapshot>();
            CellSnapshot deleted = null;
            for (int i = 0; i < ncells; i++)
            {
                int cellOff = Be16(page, ptrBase + 2 * i);
                if (i == cellIndex)
                {
                    deleted = SnapshotCell(page, header, cellOff);
                    continue;
                }
                kept.Add(SnapshotCell(page, header, cellOff));
            }

            int sum = ptrEnd;
            foreach (CellSnapshot snap in kept)
            {
                sum += snap.Raw.Length;
            }
            if (sum > usable)
            {
                throw new InvalidOperationException(
                    "Cherry Studio 数据库页空间不足。");
            }
            byte[] updated = new byte[pageSize];
            Array.Copy(page, updated, pageSize);
            int cursor = usable;
            for (int i = 0; i < kept.Count; i++)
            {
                cursor -= kept[i].Raw.Length;
                Array.Copy(kept[i].Raw, 0, updated, cursor, kept[i].Raw.Length);
                updated[ptrBase + 2 * i] = (byte)(cursor >> 8);
                updated[ptrBase + 2 * i + 1] = (byte)(cursor & 0xFF);
            }
            for (int i = kept.Count; i < ncells; i++)
            {
                updated[ptrBase + 2 * i] = 0;
                updated[ptrBase + 2 * i + 1] = 0;
            }
            for (int i = ptrEnd; i < cursor; i++)
            {
                updated[i] = 0;
            }
            updated[header + 1] = 0;
            updated[header + 2] = 0;
            updated[header + 3] = (byte)(kept.Count >> 8);
            updated[header + 3 + 1] = (byte)(kept.Count & 0xFF);
            updated[header + 5] = (byte)(cursor >> 8);
            updated[header + 5 + 1] = (byte)(cursor & 0xFF);
            pageCache[leafPage] = updated;
            MarkDirty(leafPage);
            foreach (CherryStudioIndex index in table.Indexes)
            {
                IndexDeleteByRowId(index, rowId);
            }
            // Return the deleted row's overflow pages to the freelist so
            // they do not become orphans integrity_check would flag.
            if (deleted != null && deleted.Overflow)
            {
                FreeOverflowChain(deleted.OverflowHead);
            }
        }

        // ------------------------------------------------------------------
        // Index maintenance
        // ------------------------------------------------------------------
        //
        // Inserting, deleting or updating a row must keep every index over
        // the table in sync. Index b-trees use the same page types as table
        // b-trees (leaf 0x0A, interior 0x02) but leaf cells carry no separate
        // rowid varint: the cell payload is the index entry record whose last
        // value is the rowid. Interior index cells hold separator entries
        // (full entries including the rowid) next to their child pointer; the
        // separator is the smallest entry of its right-hand subtree.
        //
        // Verified byte-for-byte against a live Cherry Studio 2.x database and
        // a node:sqlite control. All indexes in practice are single-level
        // leaf-root trees with kilobytes of headroom; interior levels are
        // handled for lookup and deletion, and a leaf that cannot fit an
        // entry is reported instead of split.

        // Builds the index entry record for a row: the index's key column
        // values followed by the rowid.
        private static byte[] BuildIndexEntry(CherryStudioTable table,
            CherryStudioIndex index, List<object> values, long rowId)
        {
            var key = new List<object>();
            foreach (int position in index.ColumnIndexes)
            {
                key.Add(position < values.Count ? values[position] : null);
            }
            key.Add(rowId);
            return EncodeRecord(key);
        }

        // SQLite value ordering: NULL < numeric < text < blob.
        private static int CompareIndexValues(object x, object y)
        {
            if (x == null && y == null)
            {
                return 0;
            }
            if (x == null)
            {
                return -1;
            }
            if (y == null)
            {
                return 1;
            }
            int rx = ValueRank(x);
            int ry = ValueRank(y);
            if (rx != ry)
            {
                return rx < ry ? -1 : 1;
            }
            if (rx == 1)
            {
                double a = Convert.ToDouble(x);
                double b = Convert.ToDouble(y);
                return a < b ? -1 : a > b ? 1 : 0;
            }
            if (rx == 2)
            {
                return string.CompareOrdinal((string)x, (string)y);
            }
            byte[] bx = (byte[])x;
            byte[] by = (byte[])y;
            int n = Math.Min(bx.Length, by.Length);
            for (int i = 0; i < n; i++)
            {
                if (bx[i] != by[i])
                {
                    return bx[i] < by[i] ? -1 : 1;
                }
            }
            return bx.Length < by.Length ? -1 :
                bx.Length > by.Length ? 1 : 0;
        }

        private static int ValueRank(object value)
        {
            if (value is string)
            {
                return 2;
            }
            if (value is byte[])
            {
                return 3;
            }
            return 1; // long / int / double / float
        }

        private static int CompareEntryLists(List<object> a, List<object> b)
        {
            int n = Math.Min(a.Count, b.Count);
            for (int i = 0; i < n; i++)
            {
                int c = CompareIndexValues(a[i], b[i]);
                if (c != 0)
                {
                    return c;
                }
            }
            return a.Count < b.Count ? -1 : a.Count > b.Count ? 1 : 0;
        }

        // Descends the index b-tree to the leaf cell position where `entry`
        // belongs: the first cell sorting after it (or the end of the page).
        private void IndexLocate(CherryStudioIndex index, byte[] entry,
            out long leafPage, out int cellIndex)
        {
            List<object> entryValues = DecodeRecord(entry);
            long pgno = index.RootPage;
            for (;;)
            {
                byte[] page = ReadPage(pgno);
                int header = pgno == 1 ? 100 : 0;
                int type = page[header];
                int ncells = Be16(page, header + 3);
                if (type == IndexLeafPageType)
                {
                    int ptrBase = header + 8;
                    int position = ncells;
                    for (int i = 0; i < ncells; i++)
                    {
                        int cellOff = Be16(page, ptrBase + 2 * i);
                        int plenLen;
                        long plen = ReadVarint(page, cellOff, out plenLen);
                        if (plen > page.Length)
                        {
                            break;
                        }
                        var record = new byte[plen];
                        Array.Copy(page, cellOff + plenLen, record, 0,
                            (int)plen);
                        int c = CompareEntryLists(DecodeRecord(record),
                            entryValues);
                        if (c > 0)
                        {
                            position = i;
                            break;
                        }
                    }
                    leafPage = pgno;
                    cellIndex = position;
                    return;
                }
                if (type == InteriorIndexPageType)
                {
                    int ptrBase = header + 12;
                    long child = Be32(page, header + 8); // rightmost subtree
                    for (int i = 0; i < ncells; i++)
                    {
                        int cellOff = Be16(page, ptrBase + 2 * i);
                        int plenLen;
                        long plen = ReadVarint(page, cellOff + 4, out plenLen);
                        if (plen > page.Length)
                        {
                            break;
                        }
                        var record = new byte[plen];
                        Array.Copy(page, cellOff + 4 + plenLen, record, 0,
                            (int)plen);
                        int c = CompareEntryLists(DecodeRecord(record),
                            entryValues);
                        if (c > 0)
                        {
                            // The entry sorts before this separator, so it
                            // lives in the separator cell's child subtree.
                            child = Be32(page, cellOff);
                            break;
                        }
                    }
                    if (child == 0)
                    {
                        throw new InvalidOperationException(
                            "索引 " + index.Name + " 的树不完整。");
                    }
                    pgno = child;
                    continue;
                }
                throw new InvalidOperationException(
                    "索引 " + index.Name + " 出现未知页类型 0x" +
                    type.ToString("x2") + "。");
            }
        }

        // Inserts one entry into an index, repacking its leaf page. Index
        // leaves hold far fewer bytes than a page in practice; a leaf that
        // cannot fit the entry is reported instead of split.
        private void IndexInsertEntry(CherryStudioTable table,
            CherryStudioIndex index, List<object> values, long rowId)
        {
            if (index.ColumnIndexes.Count == 0)
            {
                return; // columns unknown: leave this index untouched
            }
            byte[] entry = BuildIndexEntry(table, index, values, rowId);
            long leafPage;
            int cellIndex;
            IndexLocate(index, entry, out leafPage, out cellIndex);
            byte[] page = ReadPage(leafPage);
            int header = leafPage == 1 ? 100 : 0;
            int ncells = Be16(page, header + 3);
            int ptrBase = header + 8;
            var raws = new List<byte[]>();
            for (int i = 0; i < ncells; i++)
            {
                int cellOff = Be16(page, ptrBase + 2 * i);
                int plenLen;
                long plen = ReadVarint(page, cellOff, out plenLen);
                var raw = new byte[plenLen + (int)plen];
                Array.Copy(page, cellOff, raw, 0, raw.Length);
                raws.Add(raw);
            }
            var cell = new List<byte>();
            WriteVarint(cell, entry.Length);
            cell.AddRange(entry);
            raws.Insert(cellIndex, cell.ToArray());
            int used = ptrBase + 2 * raws.Count;
            foreach (byte[] raw in raws)
            {
                used += raw.Length;
            }
            if (used > usable)
            {
                throw new InvalidOperationException(
                    "索引 " + index.Name + " 的页空间不足,请关闭 Cherry Studio " +
                    "清理数据后重试。");
            }
            byte[] updated = new byte[pageSize];
            Array.Copy(page, updated, pageSize);
            int cursor = usable;
            for (int i = 0; i < raws.Count; i++)
            {
                cursor -= raws[i].Length;
                Array.Copy(raws[i], 0, updated, cursor, raws[i].Length);
                updated[ptrBase + 2 * i] = (byte)(cursor >> 8);
                updated[ptrBase + 2 * i + 1] = (byte)(cursor & 0xFF);
            }
            for (int i = ptrBase + 2 * raws.Count; i < ptrBase + 2 * ncells; i++)
            {
                updated[i] = 0;
            }
            for (int i = ptrBase + 2 * raws.Count; i < cursor; i++)
            {
                updated[i] = 0;
            }
            updated[header + 1] = 0;
            updated[header + 2] = 0;
            updated[header + 3] = (byte)(raws.Count >> 8);
            updated[header + 4] = (byte)(raws.Count & 0xFF);
            updated[header + 5] = (byte)(cursor >> 8);
            updated[header + 6] = (byte)(cursor & 0xFF);
            pageCache[leafPage] = updated;
            MarkDirty(leafPage);
        }

        // Removes the entry for a rowid from an index by scanning leaf cells
        // (index records are small and always inline). Interior separator
        // entries carry the rowid too and are removed the same way.
        private bool IndexDeleteByRowId(CherryStudioIndex index, long rowId)
        {
            if (index.ColumnIndexes.Count == 0)
            {
                return false;
            }
            return IndexDeleteRec(index.RootPage, rowId);
        }

        private bool IndexDeleteRec(long pgno, long rowId)
        {
            byte[] page = ReadPage(pgno);
            int header = pgno == 1 ? 100 : 0;
            int type = page[header];
            int ncells = Be16(page, header + 3);
            int ptrBase = header +
                (type == InteriorIndexPageType ? 12 : 8);
            bool interior = type == InteriorIndexPageType;
            if (type == IndexLeafPageType || interior)
            {
                int payloadBase = interior ? 4 : 0;
                for (int i = 0; i < ncells; i++)
                {
                    int cellOff = Be16(page, ptrBase + 2 * i);
                    int plenLen;
                    long plen = ReadVarint(page, cellOff + payloadBase,
                        out plenLen);
                    if (plen > page.Length)
                    {
                        continue;
                    }
                    var record = new byte[plen];
                    Array.Copy(page, cellOff + payloadBase + plenLen, record,
                        0, (int)plen);
                    List<object> values = DecodeRecord(record);
                    object last = values.Count > 0
                        ? values[values.Count - 1] : null;
                    if (!(last is long) || (long)last != rowId)
                    {
                        continue;
                    }
                    IndexRemoveCell(pgno, header, type, ptrBase, i);
                    return true;
                }
            }
            if (interior)
            {
                // Not among this page's cells: visit the child subtrees.
                var children = new HashSet<long>();
                for (int i = 0; i < ncells; i++)
                {
                    int cellOff = Be16(page, ptrBase + 2 * i);
                    long child = Be32(page, cellOff);
                    if (child != 0)
                    {
                        children.Add(child);
                    }
                }
                for (int i = 0; i < ncells; i++)
                {
                    int cellOff = Be16(page, ptrBase + 2 * i);
                    long child = Be32(page, cellOff);
                    if (child != 0 && IndexDeleteRec(child, rowId))
                    {
                        return true;
                    }
                }
                long rightmost = Be32(page, header + 8);
                if (rightmost != 0 && !children.Contains(rightmost) &&
                    IndexDeleteRec(rightmost, rowId))
                {
                    return true;
                }
            }
            return false;
        }

        // Removes cell `cellIndex` from an index page (leaf or interior) and
        // repacks the remaining cells downward from the end of the page.
        private void IndexRemoveCell(long pgno, int header, int type,
            int ptrBase, int cellIndex)
        {
            byte[] page = ReadPage(pgno);
            int ncells = Be16(page, header + 3);
            int payloadBase = type == InteriorIndexPageType ? 4 : 0;
            var raws = new List<byte[]>();
            for (int i = 0; i < ncells; i++)
            {
                if (i == cellIndex)
                {
                    continue;
                }
                int cellOff = Be16(page, ptrBase + 2 * i);
                int plenLen;
                long plen = ReadVarint(page, cellOff + payloadBase, out plenLen);
                int local = payloadBase + plenLen + (int)plen;
                var raw = new byte[local];
                Array.Copy(page, cellOff, raw, 0, local);
                raws.Add(raw);
            }
            int used = ptrBase + 2 * raws.Count;
            foreach (byte[] raw in raws)
            {
                used += raw.Length;
            }
            if (used > usable)
            {
                throw new InvalidOperationException("索引页重排失败。");
            }
            byte[] updated = new byte[pageSize];
            Array.Copy(page, updated, pageSize);
            int cursor = usable;
            for (int i = 0; i < raws.Count; i++)
            {
                cursor -= raws[i].Length;
                Array.Copy(raws[i], 0, updated, cursor, raws[i].Length);
                updated[ptrBase + 2 * i] = (byte)(cursor >> 8);
                updated[ptrBase + 2 * i + 1] = (byte)(cursor & 0xFF);
            }
            for (int i = ptrBase + 2 * raws.Count; i < ptrBase + 2 * ncells; i++)
            {
                updated[i] = 0;
            }
            for (int i = ptrBase + 2 * raws.Count; i < cursor; i++)
            {
                updated[i] = 0;
            }
            updated[header + 1] = 0;
            updated[header + 2] = 0;
            updated[header + 3] = (byte)(raws.Count >> 8);
            updated[header + 4] = (byte)(raws.Count & 0xFF);
            updated[header + 5] = (byte)(cursor >> 8);
            updated[header + 6] = (byte)(cursor & 0xFF);
            pageCache[pgno] = updated;
            MarkDirty(pgno);
        }

        // Counts the entries held by an index (leaf cells plus interior
        // separator cells). Tests use this to prove every index stays in
        // step with its table: one entry per row, exactly what SQLite's
        // integrity_check verifies ("wrong # of entries in index ...").
        internal int IndexEntryCount(CherryStudioIndex index)
        {
            return IndexCountRec(index.RootPage);
        }

        private int IndexCountRec(long pgno)
        {
            byte[] page = ReadPage(pgno);
            int header = pgno == 1 ? 100 : 0;
            int type = page[header];
            int ncells = Be16(page, header + 3);
            if (type == IndexLeafPageType)
            {
                return ncells;
            }
            if (type == InteriorIndexPageType)
            {
                int ptrBase = header + 12;
                int count = ncells; // every interior cell holds a separator
                var children = new HashSet<long>();
                for (int i = 0; i < ncells; i++)
                {
                    int cellOff = Be16(page, ptrBase + 2 * i);
                    children.Add(Be32(page, cellOff));
                }
                for (int i = 0; i < ncells; i++)
                {
                    int cellOff = Be16(page, ptrBase + 2 * i);
                    long child = Be32(page, cellOff);
                    if (child != 0)
                    {
                        count += IndexCountRec(child);
                    }
                }
                long rightmost = Be32(page, header + 8);
                if (rightmost != 0 && !children.Contains(rightmost))
                {
                    count += IndexCountRec(rightmost);
                }
                return count;
            }
            return 0;
        }

        // ------------------------------------------------------------------
        // Persistence
        // ------------------------------------------------------------------

        internal void Save()
        {
            if (dirtyPages.Count == 0)
            {
                return;
            }
            if (walMode)
            {
                AppendWalFrames();
            }
            else
            {
                foreach (long pgno in dirtyPages)
                {
                    byte[] page = pageCache[pgno];
                    dbStream.Seek((pgno - 1) * pageSize, SeekOrigin.Begin);
                    dbStream.Write(page, 0, page.Length);
                }
                dbStream.Flush();
            }
            dirtyPages.Clear();
        }

        private void AppendWalFrames()
        {
            long newPageCount = Math.Max(dbPageCount, maxPageSeen);
            // Refresh the in-header page count so a later checkpoint stays
            // consistent even if this process is the last writer.
            byte[] headerPage = ReadPage(1);
            WriteUInt32At(headerPage, 28, (uint)newPageCount);
            pageCache[1] = headerPage;
            dirtyPages.Add(1);

            var pgnoList = new List<long>(dirtyPages);
            pgnoList.Sort();

            if (!walExists || walBuffer == null)
            {
                CreateFreshWal();
            }

            // Truncate anything past the verified prefix, then append one
            // checksum-chained frame per dirty page. The final frame carries
            // the post-commit database size.
            using (var fs = new FileStream(walPath, FileMode.Open,
                FileAccess.Write, FileShare.ReadWrite))
            {
                if (fs.Length > walValidLength)
                {
                    fs.SetLength(walValidLength);
                }
                fs.Seek(walValidLength, SeekOrigin.Begin);

                for (int i = 0; i < pgnoList.Count; i++)
                {
                    long pgno = pgnoList[i];
                    byte[] page = pageCache[pgno];
                    bool last = i == pgnoList.Count - 1;
                    byte[] prefix = new byte[8];
                    WriteUInt32At(prefix, 0, (uint)pgno);
                    WriteUInt32At(prefix, 4,
                        last ? (uint)newPageCount : (uint)0);
                    uint[] chained = Checksum(prefix, 0, 8, page, 0,
                        page.Length, walCk1, walCk2);
                    var frame = new List<byte>();
                    frame.AddRange(prefix);
                    WriteUInt32(frame, walSalt1);
                    WriteUInt32(frame, walSalt2);
                    WriteUInt32(frame, chained[0]);
                    WriteUInt32(frame, chained[1]);
                    byte[] frameBytes = frame.ToArray();
                    fs.Write(frameBytes, 0, frameBytes.Length);
                    fs.Write(page, 0, page.Length);
                    walCk1 = chained[0];
                    walCk2 = chained[1];
                }
                fs.Flush();
            }

            walValidLength += (long)pgnoList.Count * (24 + pageSize);
            if (walBuffer == null)
            {
                walBuffer = new byte[32];
            }
            if (newPageCount > maxPageSeen)
            {
                maxPageSeen = newPageCount;
            }
            dbPageCount = newPageCount;
        }

        private static void WriteUInt32(List<byte> output, uint value)
        {
            output.Add((byte)(value >> 24));
            output.Add((byte)(value >> 16));
            output.Add((byte)(value >> 8));
            output.Add((byte)value);
        }

        private void CreateFreshWal()
        {
            var header = new List<byte>();
            WriteUInt32(header, WalMagic);
            WriteUInt32(header, WalVersion);
            WriteUInt32(header, (uint)pageSize);
            WriteUInt32(header, 0); // checkpoint sequence
            Random random = new Random();
            walSalt1 = (uint)random.Next();
            walSalt2 = (uint)random.Next();
            WriteUInt32(header, walSalt1);
            WriteUInt32(header, walSalt2);
            uint[] ck = Checksum(header.ToArray(), 0, 24, null, 0, 0, 0, 0);
            WriteUInt32(header, ck[0]);
            WriteUInt32(header, ck[1]);
            walCk1 = ck[0];
            walCk2 = ck[1];
            walBuffer = header.ToArray();
            walValidLength = 32;
            walExists = true;
            // Persist the fresh header so subsequent frame appends land
            // after it; a stale WAL (bad header checksum) is replaced.
            using (var fs = new FileStream(walPath, FileMode.Create,
                FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(walBuffer, 0, walBuffer.Length);
                fs.Flush();
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            try
            {
                dbStream.Dispose();
            }
            catch
            {
            }
        }

        private bool disposed;
    }
}