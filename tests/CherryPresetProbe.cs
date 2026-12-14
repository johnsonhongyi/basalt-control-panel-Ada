using System;
using System.Collections.Generic;
using System.IO;

namespace BasaltLauncher
{
    /// <summary>
    /// End-to-end check of the Cherry Studio preset against a copied
    /// cherrystudio.sqlite: Configure (update path), Inspect, re-configure
    /// on another port, Undo. Run:
    ///   cherry-preset-probe.exe &lt;dir-containing-cherrystudio.sqlite&gt;
    /// </summary>
    internal static class CherryPresetProbe
    {
        private static int failures;

        private static void Check(bool condition, string label)
        {
            Console.WriteLine((condition ? "OK   " : "FAIL ") + label);
            if (!condition)
            {
                failures++;
            }
        }

        private static CherryStudioTable Table(
            List<CherryStudioTable> tables, string name)
        {
            foreach (CherryStudioTable table in tables)
            {
                if (table.Name == name)
                {
                    return table;
                }
            }
            return null;
        }

        private static List<CherryStudioRow> BasaltProviders(
            CherryStudioDatabase db, CherryStudioTable providerTable)
        {
            int nameIndex = db.ColumnIndex(providerTable, "name");
            int endpointIndex = db.ColumnIndex(providerTable,
                "endpoint_configs");
            var found = new List<CherryStudioRow>();
            foreach (CherryStudioRow row in db.Scan(providerTable))
            {
                string name = row.Values.Count > nameIndex
                    ? row.Values[nameIndex] as string : null;
                string endpoint = row.Values.Count > endpointIndex
                    ? row.Values[endpointIndex] as string : null;
                if (string.Equals(name, "basalt",
                        StringComparison.OrdinalIgnoreCase) ||
                    (endpoint != null &&
                        endpoint.IndexOf("127.0.0.1",
                            StringComparison.Ordinal) >= 0))
                {
                    found.Add(row);
                }
            }
            return found;
        }

        private static List<CherryStudioRow> ModelsOf(
            CherryStudioDatabase db, CherryStudioTable modelTable,
            string providerId)
        {
            int pidIndex = db.ColumnIndex(modelTable, "provider_id");
            var found = new List<CherryStudioRow>();
            foreach (CherryStudioRow row in db.Scan(modelTable))
            {
                if (row.Values.Count > pidIndex &&
                    string.Equals(Convert.ToString(row.Values[pidIndex]),
                        providerId, StringComparison.Ordinal))
                {
                    found.Add(row);
                }
            }
            return found;
        }

        [STAThread]
        private static void Main(string[] args)
        {
            string dir = args.Length > 0 ? args[0]
                : AppDomain.CurrentDomain.BaseDirectory;
            string dbPath = Path.Combine(dir, "cherrystudio.sqlite");
            Environment.SetEnvironmentVariable("CHERRYSTUDIO_DATA", dir);

            // 1. Configure against the existing basalt provider (update).
            AgentPresetOutcome result = AgentPresets.Configure(
                AgentPresetKind.CherryStudio,
                "http://127.0.0.1:8081/v1", "local",
                "Qwen4-35B-A3B-abliterated-NVFP4");
            Check(result.Applied, "configure applied: " + result.Message);

            string providerId = null;
            using (var db = new CherryStudioDatabase(dbPath))
            {
                List<CherryStudioTable> tables = db.LoadTables(
                    "user_provider", "user_model");
                CherryStudioTable providerTable = Table(tables,
                    "user_provider");
                CherryStudioTable modelTable = Table(tables, "user_model");
                Check(providerTable != null && modelTable != null,
                    "tables loaded");
                Check(providerTable != null &&
                    providerTable.Columns.Contains("updated_at"),
                    "user_provider has updated_at (" +
                    (providerTable == null ? 0 :
                        providerTable.Columns.Count) + " cols)");
                if (providerTable == null || modelTable == null)
                {
                    Finish();
                    return;
                }

                List<CherryStudioRow> providers =
                    BasaltProviders(db, providerTable);
                Check(providers.Count == 1,
                    "exactly one basalt provider (" + providers.Count +
                    ")");
                if (providers.Count == 1)
                {
                    CherryStudioRow prow = providers[0];
                    providerId = Convert.ToString(prow.Values[
                        db.ColumnIndex(providerTable, "provider_id")]);
                    string endpoint = Convert.ToString(prow.Values[
                        db.ColumnIndex(providerTable, "endpoint_configs")]);
                    Check(endpoint.Contains("http://127.0.0.1:8081/v1"),
                        "endpoint aligned: " + endpoint);
                    string keys = Convert.ToString(prow.Values[
                        db.ColumnIndex(providerTable, "api_keys")]);
                    Check(keys.Contains("\"key\":\"local\""),
                        "api key written");
                    Check(Convert.ToInt64(prow.Values[
                        db.ColumnIndex(providerTable, "is_enabled")]) == 1L,
                        "provider enabled");

                    List<CherryStudioRow> models =
                        ModelsOf(db, modelTable, providerId);
                    int qwen4 = 0;
                    foreach (CherryStudioRow row in models)
                    {
                        if (!Convert.ToString(row.Values[
                            db.ColumnIndex(modelTable, "id")]).EndsWith(
                            "::Qwen4-35B-A3B-abliterated-NVFP4"))
                        {
                            continue;
                        }
                        qwen4++;
                        string caps = Convert.ToString(row.Values[
                            db.ColumnIndex(modelTable, "capabilities")]);
                        string modes = Convert.ToString(row.Values[
                            db.ColumnIndex(modelTable, "input_modalities")]);
                        string reasoning = Convert.ToString(row.Values[
                            db.ColumnIndex(modelTable, "reasoning")]);
                        Check(caps.Contains("image-recognition") &&
                            caps.Contains("function-call") &&
                            caps.Contains("reasoning"),
                            "capabilities full: " + caps);
                        Check(modes.Contains("image") &&
                            modes.Contains("text"),
                            "modalities text+image: " + modes);
                        Check(Convert.ToInt64(row.Values[
                            db.ColumnIndex(modelTable,
                                "input_modalities_explicit")]) == 1L,
                            "modalities explicit");
                        Check(Convert.ToInt64(row.Values[
                            db.ColumnIndex(modelTable,
                                "supports_streaming")]) == 1L,
                            "streaming on");
                        Check(reasoning.Contains("\"defaultEffort\":\"max\"") &&
                            reasoning.Contains("xhigh"),
                            "reasoning aligned: " + reasoning);
                    }
                    Check(qwen4 == 1,
                        "exactly one Qwen4 model row (" + qwen4 + ")");
                }
            }

            // 2. Inspect must report ready after Configure.
            AgentPresetInfo info =
                AgentPresets.Inspect(AgentPresetKind.CherryStudio);
            Check(info.Installed && info.Ready && info.HasBasalt,
                "inspect ready: " + info.State + " / " + info.Detail);

            // 3. Re-configure on another port: URL retargets, rows stay single.
            result = AgentPresets.Configure(AgentPresetKind.CherryStudio,
                "http://127.0.0.1:8085/v1", "local",
                "Qwen4-35B-A3B-abliterated-NVFP4");
            Check(result.Applied, "second configure applied");
            using (var db = new CherryStudioDatabase(dbPath))
            {
                List<CherryStudioTable> tables = db.LoadTables(
                    "user_provider", "user_model");
                CherryStudioTable providerTable = Table(tables,
                    "user_provider");
                List<CherryStudioRow> providers =
                    BasaltProviders(db, providerTable);
                Check(providers.Count == 1,
                    "still one basalt provider after re-configure (" +
                    providers.Count + ")");
                if (providers.Count == 1)
                {
                    string endpoint = Convert.ToString(providers[0].Values[
                        db.ColumnIndex(providerTable, "endpoint_configs")]);
                    Check(endpoint.Contains("http://127.0.0.1:8085/v1"),
                        "endpoint retargeted: " + endpoint);
                }
            }

            // 4. Undo removes provider + its models.
            AgentPresetOutcome undo =
                AgentPresets.Undo(AgentPresetKind.CherryStudio);
            Check(undo.Applied, "undo applied: " + undo.Message);
            using (var db = new CherryStudioDatabase(dbPath))
            {
                List<CherryStudioTable> tables = db.LoadTables(
                    "user_provider", "user_model");
                CherryStudioTable providerTable = Table(tables,
                    "user_provider");
                CherryStudioTable modelTable = Table(tables, "user_model");
                List<CherryStudioRow> providers =
                    BasaltProviders(db, providerTable);
                Check(providers.Count == 0,
                    "no basalt provider after undo (" + providers.Count +
                    ")");
                if (providerId != null && modelTable != null)
                {
                    List<CherryStudioRow> models =
                        ModelsOf(db, modelTable, providerId);
                    Check(models.Count == 0,
                        "no orphan models after undo (" + models.Count +
                        ")");
                }
            }
            AgentPresetInfo afterUndo =
                AgentPresets.Inspect(AgentPresetKind.CherryStudio);
            Check(!afterUndo.HasBasalt,
                "inspect after undo: " + afterUndo.State);

            Finish();
        }

        private static void Finish()
        {
            Console.WriteLine(failures == 0
                ? "PRESET PROBE PASS"
                : "PRESET PROBE FAIL (" + failures + ")");
            Environment.Exit(failures == 0 ? 0 : 1);
        }
    }
}