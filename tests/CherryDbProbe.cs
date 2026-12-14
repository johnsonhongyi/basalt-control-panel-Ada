using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BasaltLauncher
{
    // Scratch harness (not shipped): exercises CherryStudioDatabase against a
    // copy of the real Cherry Studio database.
    internal static class CherryDbProbe
    {
        [STAThread]
        static void Main(string[] args)
        {
            string path = Path.Combine(args[0], "cherrystudio.sqlite");
            int failures = 0;

            using (var db = new CherryStudioDatabase(path))
            {
                List<CherryStudioTable> tables =
                    db.LoadTables("user_provider", "user_model");
                foreach (CherryStudioTable table in tables)
                {
                    Console.WriteLine("TABLE " + table.Name +
                        " root=" + table.RootPage +
                        " cols=" + string.Join(",",
                            table.Columns.ToArray()));
                }
                if (tables.Count != 2)
                {
                    Console.WriteLine("FAIL: expected 2 tables");
                    failures++;
                }

                CherryStudioTable providerTable = null;
                CherryStudioTable modelTable = null;
                foreach (CherryStudioTable table in tables)
                {
                    if (table.Name == "user_provider") providerTable = table;
                    if (table.Name == "user_model") modelTable = table;
                }

                // Locate the basalt provider + model rows.
                CherryStudioRow providerRow = null;
                int scanned = 0;
                foreach (CherryStudioRow row in db.Scan(providerTable))
                {
                    scanned++;
                    if (scanned <= 3 || scanned >= 71)
                    {
                        Console.WriteLine("DBG row " + scanned + " cell0=" +
                            (row.Values.Count > 0
                                ? Convert.ToString(row.Values[0]) : "<none>"));
                    }
                    string id = row.Values[0] as string;
                    if (id != null && id.StartsWith("171be41b"))
                    {
                        providerRow = row;
                    }
                }
                Console.WriteLine("DBG scanned=" + scanned);
                if (providerRow == null)
                {
                    Console.WriteLine("FAIL: basalt provider row not found");
                    return;
                }
                Console.WriteLine("provider rowid=" + providerRow.RowId +
                    " name=" + providerRow.Values[2]);

                CherryStudioRow modelRow = null;
                foreach (CherryStudioRow row in db.Scan(modelTable))
                {
                    string providerId = row.Values[
                        modelTable.Columns.IndexOf("provider_id")] as string;
                    string modelId = row.Values[
                        modelTable.Columns.IndexOf("model_id")] as string;
                    if (providerId != null && providerId.StartsWith("171be41b") &&
                        modelId != null &&
                        modelId.StartsWith("Qwen4-35B-A3B"))
                    {
                        modelRow = row;
                    }
                }
                if (modelRow == null)
                {
                    Console.WriteLine("FAIL: qwen model row not found");
                    return;
                }
                int capsIndex = modelTable.Columns.IndexOf("capabilities");
                int notesIndex = modelTable.Columns.IndexOf("notes");
                Console.WriteLine("model rowid=" + modelRow.RowId +
                    " caps=" + modelRow.Values[capsIndex]);

                // 1) Update: normal field + oversized notes (overflow path).
                StringBuilder big = new StringBuilder();
                for (int i = 0; i < 60; i++)
                {
                    big.Append("probe-overflow-0123456789");
                }
                List<object> updated = new List<object>(modelRow.Values);
                updated[capsIndex] = "[\"reasoning\",\"function-call\"," +
                    "\"image-recognition\"]";
                updated[notesIndex] = big.ToString();
                db.UpdateRow(modelTable, modelRow.RowId, updated);

                // 2) Insert a probe provider row.
                List<object> values = new List<object>();
                for (int i = 0; i < providerTable.Columns.Count; i++)
                {
                    values.Add(null);
                }
                values[0] = "probe-provider-1";
                int nameIndex = providerTable.Columns.IndexOf("name");
                values[nameIndex] = "probe";
                long insertedRowId = db.InsertRow(providerTable, values);
                Console.WriteLine("inserted rowid=" + insertedRowId);
                db.Save();
            }

            // 3) Reopen (simulates Cherry Studio reading our frames) and
            //    verify everything round-tripped.
            using (var db = new CherryStudioDatabase(path))
            {
                List<CherryStudioTable> tables =
                    db.LoadTables("user_provider", "user_model");
                CherryStudioTable providerTable = null;
                CherryStudioTable modelTable = null;
                foreach (CherryStudioTable table in tables)
                {
                    if (table.Name == "user_provider") providerTable = table;
                    if (table.Name == "user_model") modelTable = table;
                }
                CherryStudioRow modelRow = null;
                foreach (CherryStudioRow row in db.Scan(modelTable))
                {
                    string providerId = row.Values[
                        modelTable.Columns.IndexOf("provider_id")] as string;
                    if (providerId != null && providerId.StartsWith("171be41b") &&
                        (row.Values[
                            modelTable.Columns.IndexOf("model_id")] as string ?? "")
                            .StartsWith("Qwen4-35B-A3B"))
                    {
                        modelRow = row;
                    }
                }
                if (modelRow == null)
                {
                    Console.WriteLine("FAIL: model row missing after save");
                    failures++;
                }
                else
                {
                    int capsIndex = modelTable.Columns.IndexOf("capabilities");
                    int notesIndex = modelTable.Columns.IndexOf("notes");
                    string caps = modelRow.Values[capsIndex] as string;
                    string notes = modelRow.Values[notesIndex] as string;
                    if (caps != "[\"reasoning\",\"function-call\",\"image-recognition\"]")
                    {
                        Console.WriteLine("FAIL: caps=" + caps);
                        failures++;
                    }
                    if (notes == null || notes.Length != 1500)
                    {
                        Console.WriteLine("FAIL: notes length=" +
                            (notes == null ? -1 : notes.Length));
                        failures++;
                    }
                    else
                    {
                        Console.WriteLine("overflow notes round-trip OK (1500)");
                    }
                }
                CherryStudioRow probeRow = db.FindRow(providerTable,
                    delegate(CherryStudioRow row)
                    {
                        return (row.Values[0] as string) == "probe-provider-1";
                    });
                if (probeRow == null ||
                    (probeRow.Values[
                        providerTable.Columns.IndexOf("name")] as string) != "probe")
                {
                    Console.WriteLine("FAIL: probe insert missing");
                    failures++;
                }
                else
                {
                    Console.WriteLine("insert round-trip OK");
                    // 4) Delete it again and clear the notes.
                    List<object> cleared = new List<object>(probeRow.Values);
                    db.DeleteRow(providerTable, probeRow.RowId);
                    int notesIndex = modelTable.Columns.IndexOf("notes");
                    CherryStudioRow modelRow2 = null;
                    foreach (CherryStudioRow row in db.Scan(modelTable))
                    {
                        string providerId = row.Values[
                            modelTable.Columns.IndexOf("provider_id")] as string;
                        if (providerId != null &&
                            providerId.StartsWith("171be41b"))
                        {
                            modelRow2 = row;
                        }
                    }
                    List<object> restore = new List<object>(modelRow2.Values);
                    restore[notesIndex] = null;
                    db.UpdateRow(modelTable, modelRow2.RowId, restore);
                    db.Save();
                    Console.WriteLine("delete + restore saved");
                }
            }

            Console.WriteLine(failures == 0 ? "PROBE PASS" :
                "PROBE FAILURES: " + failures);
            Environment.Exit(failures == 0 ? 0 : 1);
        }
    }
}