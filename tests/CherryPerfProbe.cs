using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace BasaltLauncher
{
    /// <summary>
    /// Performance probe for the Cherry Studio writer. Two modes:
    ///   cycles &lt;dir&gt; [n]  — n full Configure+Undo business cycles against
    ///                         a live-DB copy (exercises the update, insert
    ///                         and delete paths with index maintenance).
    ///   bulk &lt;dir&gt; [n]     — inserts n synthetic model rows, then deletes
    ///                         them again, against an empty-tables fixture.
    /// Run: cherry-perf-probe.exe &lt;mode&gt; &lt;dir-containing-cherrystudio.sqlite&gt; [n]
    /// </summary>
    internal static class CherryPerfProbe
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.WriteLine(
                    "usage: cherry-perf-probe.exe <cycles|bulk> <dir> [n]");
                Environment.Exit(2);
            }
            string mode = args[0];
            string dir = args[1];
            int count = args.Length > 2 ? int.Parse(args[2]) :
                (mode == "bulk" ? 40 : 15);
            string dbPath = Path.Combine(dir, "cherrystudio.sqlite");
            if (mode == "cycles")
            {
                RunCycles(dbPath, count);
            }
            else if (mode == "bulk")
            {
                RunBulk(dbPath, count);
            }
            else
            {
                Console.WriteLine("unknown mode: " + mode);
                Environment.Exit(2);
            }
        }

        private static void RunCycles(string dbPath, int count)
        {
            string dir = Path.GetDirectoryName(dbPath);
            Environment.SetEnvironmentVariable("CHERRYSTUDIO_DATA", dir);
            string baseUrl = "http://127.0.0.1:8081/v1";
            string model = "Qwen4-35B-A3B-abliterated-NVFP4";
            var configureMs = new List<long>();
            var undoMs = new List<long>();
            for (int i = 0; i < count; i++)
            {
                Stopwatch configureWatch = Stopwatch.StartNew();
                AgentPresetOutcome configured = AgentPresets.Configure(
                    AgentPresetKind.CherryStudio, baseUrl, "local", model);
                configureWatch.Stop();
                Stopwatch undoWatch = Stopwatch.StartNew();
                AgentPresetOutcome undone =
                    AgentPresets.Undo(AgentPresetKind.CherryStudio);
                undoWatch.Stop();
                if (!configured.Applied || !undone.Applied)
                {
                    Console.WriteLine("FAIL cycle " + i + ": configure=" +
                        configured.Applied + " undo=" + undone.Applied +
                        " (" + configured.Message + " / " + undone.Message +
                        ")");
                    Environment.Exit(1);
                }
                configureMs.Add(configureWatch.ElapsedMilliseconds);
                undoMs.Add(undoWatch.ElapsedMilliseconds);
                Console.WriteLine("cycle " + (i + 1) + ": configure " +
                    configureWatch.ElapsedMilliseconds + " ms, undo " +
                    undoWatch.ElapsedMilliseconds + " ms");
            }
            Report("configure", configureMs);
            Report("undo", undoMs);
            Console.WriteLine("PERF PASS (" + count + " cycles)");
        }

        private static void RunBulk(string dbPath, int count)
        {
            // Phase 1: small rows that fit the leaf page inline.
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long insertMs;
            long deleteMs;
            using (var db = new CherryStudioDatabase(dbPath))
            {
                CherryStudioTable modelTable = LoadModelTable(db);
                int columnCount = modelTable.Columns.Count;
                Stopwatch watch = Stopwatch.StartNew();
                for (int i = 0; i < count; i++)
                {
                    db.InsertRow(modelTable,
                        BulkValues(modelTable, columnCount, i, now, 0));
                }
                db.Save();
                watch.Stop();
                insertMs = watch.ElapsedMilliseconds;
            }
            using (var db = new CherryStudioDatabase(dbPath))
            {
                CherryStudioTable modelTable = LoadModelTable(db);
                int pidIndex = db.ColumnIndex(modelTable, "provider_id");
                var bulk = new List<CherryStudioRow>();
                foreach (CherryStudioRow row in db.Scan(modelTable))
                {
                    if (Convert.ToString(row.Values[pidIndex]) ==
                        "bulk-provider")
                    {
                        bulk.Add(row);
                    }
                }
                if (bulk.Count != count)
                {
                    Console.WriteLine("FAIL: expected " + count +
                        " bulk rows after insert, found " + bulk.Count);
                    Environment.Exit(1);
                }
                Console.WriteLine("OK   " + count + " bulk rows inserted and " +
                    "read back");
                Stopwatch watch = Stopwatch.StartNew();
                foreach (CherryStudioRow row in bulk)
                {
                    db.DeleteRow(modelTable, row.RowId);
                }
                db.Save();
                watch.Stop();
                deleteMs = watch.ElapsedMilliseconds;
            }
            Console.WriteLine("insert " + count + " rows: " + insertMs +
                " ms (" + (insertMs * 1000.0 / count).ToString("F1") +
                " us/row)");
            Console.WriteLine("delete " + count + " rows: " + deleteMs +
                " ms");

            // Phase 2: oversized rows exercise the overflow-page path (the
            // first fits inline, the second spills into a page chain) while
            // the indexes stay in step.
            using (var db = new CherryStudioDatabase(dbPath))
            {
                CherryStudioTable modelTable = LoadModelTable(db);
                int columnCount = modelTable.Columns.Count;
                for (int i = 0; i < 2; i++)
                {
                    db.InsertRow(modelTable,
                        BulkValues(modelTable, columnCount, 100 + i, now,
                            2048));
                }
                db.Save();
            }
            using (var db = new CherryStudioDatabase(dbPath))
            {
                CherryStudioTable modelTable = LoadModelTable(db);
                int pidIndex = db.ColumnIndex(modelTable, "provider_id");
                int found = 0;
                var rows = new List<CherryStudioRow>();
                foreach (CherryStudioRow row in db.Scan(modelTable))
                {
                    if (Convert.ToString(row.Values[pidIndex]) ==
                        "bulk-provider")
                    {
                        found++;
                        rows.Add(row);
                    }
                }
                if (found != 2)
                {
                    Console.WriteLine("FAIL: expected 2 overflow rows, found " +
                        found);
                    Environment.Exit(1);
                }
                foreach (CherryStudioRow row in rows)
                {
                    db.DeleteRow(modelTable, row.RowId);
                }
                db.Save();
                Console.WriteLine("OK   2 oversized rows written through the " +
                    "overflow path and removed");
            }
            Console.WriteLine("PERF PASS (bulk)");
        }

        private static CherryStudioTable LoadModelTable(CherryStudioDatabase db)
        {
            List<CherryStudioTable> tables = db.LoadTables("user_model");
            foreach (CherryStudioTable table in tables)
            {
                if (table.Name == "user_model")
                {
                    return table;
                }
            }
            Console.WriteLine("FAIL: user_model table missing");
            Environment.Exit(1);
            return null;
        }

        // Builds one synthetic user_model row. `payload` pads the notes
        // column so the encoded record exceeds a leaf page when large.
        private static List<object> BulkValues(CherryStudioTable table,
            int columnCount, int index, long now, int payload)
        {
            var values = new List<object>();
            for (int c = 0; c < columnCount; c++)
            {
                values.Add(null);
            }
            Set(values, table, "id", "bulk-provider::bulk-" + index);
            Set(values, table, "provider_id", "bulk-provider");
            Set(values, table, "model_id", "bulk-" + index);
            Set(values, table, "name", "bulk-" + index);
            Set(values, table, "capabilities", "[\"function-call\"]");
            Set(values, table, "supports_streaming", 1L);
            Set(values, table, "is_enabled", 1L);
            Set(values, table, "is_hidden", 0L);
            Set(values, table, "is_deprecated", 0L);
            Set(values, table, "order_key", "z" + index.ToString("D4"));
            Set(values, table, "created_at", now);
            Set(values, table, "updated_at", now);
            if (payload > 0)
            {
                Set(values, table, "notes", new string('x', payload));
            }
            return values;
        }

        private static void Set(List<object> values,
            CherryStudioTable table, string column, object value)
        {
            values[table.Columns.IndexOf(column)] = value;
        }

        private static void Report(string label, List<long> samples)
        {
            long sum = 0;
            long max = 0;
            foreach (long ms in samples)
            {
                sum += ms;
                if (ms > max)
                {
                    max = ms;
                }
            }
            Console.WriteLine(label + ": avg " +
                (sum / Math.Max(1, samples.Count)) + " ms, max " + max +
                " ms over " + samples.Count + " samples");
        }
    }
}