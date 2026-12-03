using System.Text;
using FlowLedger.SharedKernel.Encryption;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>
/// ADR 0023 P4: a tenant-scoped export is for the user to read and move, so it must carry plaintext. The snapshot writes the raw table
/// rows (envelopes in the encrypted columns); this rewrites those CSV files with each envelope opened under its own row's context.
/// Whole-database snapshots and backups are NOT rewritten: they stay ciphertext, so a stolen backup is still protected and a restore
/// (same keys) reads them back.
/// </summary>
internal sealed class ColumnExportDecryptor(IEnvelopeCipher cipher)
{
    /// <summary>Rewrites <paramref name="path"/> (a <c>COPY ... CSV HEADER</c> file of <paramref name="table"/>) with the catalog columns decrypted. No-op for other tables.</summary>
    public async Task DecryptAsync(string table, string path, CancellationToken ct, Guid? tenant = null)
    {
        var catalog = EncryptedColumnCatalog.All.Where(c => string.Equals(c.Table, table, StringComparison.Ordinal)).ToList();
        var columns = catalog.Select(c => c.Column).ToList();
        if (columns.Count == 0)
        {
            return;
        }

        var temp = path + ".dec";
        try
        {
            using (var input = new StreamReader(path, new UTF8Encoding(false)))
            await using (var output = new StreamWriter(temp, append: false, new UTF8Encoding(false)))
            {
                var header = await ReadRecordAsync(input, ct) ?? throw new InvalidOperationException($"{table}.csv has no header.");
                var names = header.Select(f => f.Value ?? string.Empty).ToList();
                var tenantAt = names.IndexOf("tenant_id");
                var keyColumn = catalog[0].KeyColumn;
                var idAt = names.IndexOf(keyColumn);
                var targets = columns.Select(c => (Column: c, At: names.IndexOf(c))).Where(t => t.At >= 0).ToList();
                // An owned table (split notes, valuation notes) has no tenant column: a tenant export is one tenant's rows, so its tenant is the one exported.
                var owned = catalog[0].Owner is not null;
                if ((tenantAt < 0 && !(owned && tenant is not null)) || idAt < 0)
                {
                    throw new InvalidOperationException($"{table}.csv lacks tenant_id or {keyColumn}, so its encrypted columns cannot be opened.");
                }

                await WriteRecordAsync(output, header);
                while (await ReadRecordAsync(input, ct) is { } record)
                {
                    foreach (var (column, at) in targets)
                    {
                        if (record[at].Value is { } stored && cipher.IsEnvelope(stored))
                        {
                            var context = new EncryptionContext(tenantAt >= 0 ? Guid.Parse(record[tenantAt].Value!) : tenant!.Value, table, column, Guid.Parse(record[idAt].Value!).ToString("D"));
                            record[at] = new CsvField(cipher.Decrypt(stored, context), true);
                        }
                    }

                    await WriteRecordAsync(output, record);
                }
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private readonly record struct CsvField(string? Value, bool Quoted);

    /// <summary>One CSV record in PostgreSQL's <c>COPY ... CSV</c> dialect: an unquoted empty field is NULL, a quoted one is the empty string.</summary>
    private static async Task<List<CsvField>?> ReadRecordAsync(StreamReader reader, CancellationToken ct)
    {
        var fields = new List<CsvField>();
        var buffer = new char[1];
        var sb = new StringBuilder();
        var quoted = false;
        var inQuotes = false;
        var any = false;
        while (await reader.ReadAsync(buffer.AsMemory(), ct) == 1)
        {
            var c = buffer[0];
            any = true;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        _ = reader.Read();
                        sb.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    quoted = true;
                    break;
                case ',':
                    fields.Add(Finish(sb, quoted));
                    (sb, quoted) = (new StringBuilder(), false);
                    break;
                case '\n':
                    fields.Add(Finish(sb, quoted));
                    return fields;
                case '\r':
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        if (!any)
        {
            return null;
        }

        fields.Add(Finish(sb, quoted));
        return fields;
    }

    private static CsvField Finish(StringBuilder sb, bool quoted) => sb.Length == 0 && !quoted ? new CsvField(null, false) : new CsvField(sb.ToString(), quoted);

    private static async Task WriteRecordAsync(StreamWriter writer, List<CsvField> record)
    {
        var line = new StringBuilder();
        for (var i = 0; i < record.Count; i++)
        {
            if (i > 0)
            {
                line.Append(',');
            }

            if (record[i].Value is not { } value)
            {
                continue; // NULL
            }

            if (value.Length == 0 || value.AsSpan().IndexOfAny(",\"\r\n") >= 0)
            {
                line.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                line.Append(value);
            }
        }

        line.Append('\n');
        await writer.WriteAsync(line.ToString());
    }
}
