using System.Text;
using static TokenAccountant.Values;

namespace TokenAccountant;

internal static class Antigravity
{
    private sealed record Field(long? Number = null, ReadOnlyMemory<byte> Bytes = default)
    {
        internal string Text => Encoding.UTF8.GetString(Bytes.Span);
    }

    private static Dictionary<int, Field> Fields(ReadOnlyMemory<byte> bytes, params int[] wanted)
    {
        Dictionary<int, Field> values = [];
        int offset = 0;
        while (offset < bytes.Length)
        {
            var tag = Varint(bytes.Span, ref offset);
            var id = checked((int)(tag >> 3));
            var wire = tag & 7;
            switch (wire)
            {
                case 0:
                    var value = Varint(bytes.Span, ref offset);
                    if (wanted.Contains(id) && value <= long.MaxValue) values[id] = new((long)value);
                    break;
                case 1: offset += 8; break;
                case 2:
                    var length = Varint(bytes.Span, ref offset);
                    if (length > (ulong)(bytes.Length - offset)) throw new InvalidDataException("Invalid trajectory metadata length.");
                    if (wanted.Contains(id)) values[id] = new(Bytes: bytes.Slice(offset, (int)length));
                    offset += (int)length;
                    break;
                case 5: offset += 4; break;
                default: throw new InvalidDataException("Unsupported trajectory metadata field.");
            }
        }
        if (offset != bytes.Length) throw new InvalidDataException("Incomplete trajectory metadata field.");
        return values;
    }

    private static ulong Varint(ReadOnlySpan<byte> bytes, ref int offset)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64 && offset < bytes.Length; shift += 7)
        {
            var item = bytes[offset++];
            value |= (ulong)(item & 127) << shift;
            if (item < 128) return value;
        }
        throw new InvalidDataException("Invalid trajectory metadata varint.");
    }

    private static long? Timestamp(Field? field)
    {
        var parts = Fields(field?.Bytes ?? default, 1, 2);
        var seconds = parts.GetValueOrDefault(1)?.Number;
        return seconds is > 1_000_000_000 and < 5_000_000_000 ? seconds * 1000 + (parts.GetValueOrDefault(2)?.Number ?? 0) / 1_000_000 : null;
    }

    private static string Workspace(ReadOnlyMemory<byte> bytes, int depth = 0)
    {
        if (bytes.Length is 0 or > 65536 || depth > 4) return "";
        var text = Encoding.UTF8.GetString(bytes.Span);
        if (!text.Any(c => char.IsControl(c) || c == '\uFFFD') && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.IsFile)
            return uri.LocalPath;
        try
        {
            foreach (var field in Fields(bytes, Enumerable.Range(1, 32).ToArray()).Values)
                if (Workspace(field.Bytes, depth + 1) is { Length: > 0 } path) return path;
        }
        catch (InvalidDataException) { } // An unrelated field can contain plain text rather than a nested message.
        return "";
    }

    internal static Session Read(string path)
    {
        try
        {
            using var db = new Sqlite(path, readOnly: true);
            return Read(path, db, "Local history");
        }
        catch (SqliteException error) when ((error.Code & 0xFF) is 8 or 14)
        {
            using var db = new Sqlite(new Uri(path).AbsoluteUri + "?immutable=1", readOnly: true);
            return Read(path, db, "Committed local history");
        }
    }

    private static Session Read(string path, Sqlite db, string source)
    {
        var id = db.Query("SELECT cascade_id FROM trajectory_meta LIMIT 1", row => row.Text(0)).FirstOrDefault();
        var s = new Session(First(id, Path.GetFileNameWithoutExtension(path))!, "antigravity", source);
        s.Project = Workspace(db.Query("SELECT data FROM trajectory_metadata_blob WHERE id = 'main'", row => row.Blob(0)).FirstOrDefault());
        Turn? current = null;
        Dictionary<long, (long? At, string? Turn)> steps = [];
        HashSet<string> tools = [], responses = [];
        foreach (var row in db.Query("SELECT idx, step_type, status, metadata FROM steps ORDER BY idx",
            row => (Index: row.Integer(0), Type: row.Integer(1), Status: row.Integer(2), Blob: row.Blob(3))))
        {
            var metadata = Fields(row.Blob, 1, 4);
            var at = Timestamp(metadata.GetValueOrDefault(1));
            s.Touch(at);
            if (row.Type == 14) current = s.AddTurn(row.Index.ToString(), at);
            else if (current != null && at.HasValue && row.Status == 3) current.End = at;
            steps[row.Index] = (at, current?.Id);
            var tool = Fields(metadata.GetValueOrDefault(4)?.Bytes ?? default, 1, 2, 3);
            var call = tool.GetValueOrDefault(1)?.Text;
            var name = tool.GetValueOrDefault(2)?.Text;
            if (string.IsNullOrEmpty(name) || (!string.IsNullOrEmpty(call) && !tools.Add(call))) continue;
            var skill = name == "view_file" ? Skill(tool.GetValueOrDefault(3)?.Text) : null;
            s.Activity.Add(new(skill != null ? "skill" : name == "invoke_subagent" ? "agent" : "tool",
                skill ?? name, current?.Id, at, Status: row.Status == 7 ? "Failed" : null));
        }
        foreach (var row in db.Query("SELECT idx, data FROM gen_metadata ORDER BY idx", row => (Index: row.Integer(0), Blob: row.Blob(1))))
        {
            var outer = Fields(row.Blob, 1, 4);
            var generation = Fields(outer.GetValueOrDefault(1)?.Bytes ?? default, 4, 9, 19, 21);
            var usage = Fields(generation.GetValueOrDefault(4)?.Bytes ?? default, 1, 2, 3, 4, 5, 9, 10, 11);
            if (!usage.Keys.Any(key => key is 2 or 3 or 4 or 5 or 9 or 10)) continue;
            var response = First(usage.GetValueOrDefault(11)?.Text, outer.GetValueOrDefault(4)?.Text);
            if (response != null && !responses.Add(response)) continue;
            long? Count(int key) => usage.GetValueOrDefault(key)?.Number;
            var (stepTime, turnId) = steps.GetValueOrDefault(row.Index);
            var timing = Fields(generation.GetValueOrDefault(9)?.Bytes ?? default, 4);
            var at = Timestamp(timing.GetValueOrDefault(4)) ?? stepTime ?? s.End;
            var sent = Count(2).GetValueOrDefault() + Count(4).GetValueOrDefault() + Count(5).GetValueOrDefault();
            var received = Count(3) ?? Count(9).GetValueOrDefault() + Count(10).GetValueOrDefault();
            var model = First(generation.GetValueOrDefault(21)?.Text, generation.GetValueOrDefault(19)?.Text,
                Count(1) is { } modelId ? "Model " + modelId : null);
            turnId ??= s.Turns.FindLast(t => t.Start.HasValue && t.Start <= at)?.Id;
            s.Calls.Add(ModelCall.Create(at, turnId, Usage.Create(sent, received, reasoning: Count(9)), model));
            s.Touch(at);
        }
        return s;
    }
}
