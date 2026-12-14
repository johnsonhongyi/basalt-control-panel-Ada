using System;
using System.IO;

namespace BasaltLauncher
{
    // Minimal WAL-acceptance probe: deletes the single user_provider row and
    // saves, producing a tiny WAL. Used to verify that real SQLite (node)
    // accepts the frames this writer produces.
    internal static class CherryWalProbe
    {
        [STAThread]
        public static void Main(string[] args)
        {
            string dir = args.Length > 0 ? args[0]
                : Path.Combine(Path.GetTempPath(), "cherry-wal-probe");
            string dbPath = Path.Combine(dir, "cherrystudio.sqlite");
            using (var db = new CherryStudioDatabase(dbPath))
            {
                var tables = db.LoadTables("user_provider", "user_model");
                CherryStudioTable providers = null;
                for (int i = 0; i < tables.Count; i++)
                {
                    if (tables[i].Name == "user_provider") providers = tables[i];
                }
                if (providers == null) { Console.WriteLine("NO TABLE"); return; }
                var rows = db.Scan(providers);
                foreach (var row in rows)
                {
                    db.DeleteRow(providers, row.RowId);
                    Console.WriteLine("deleted rowid " + row.RowId);
                }
                db.Save();
                Console.WriteLine("SAVED");
            }
        }
    }
}