using System.Text.Json;
using CoCern.Contracts.Dashboard;
using Microsoft.Data.Sqlite;

namespace CoCern.Storage;

public sealed partial class SqliteStore
{
    private const string CaptureSchema = """
        CREATE TABLE IF NOT EXISTS task_captures (
          repository TEXT NOT NULL, board TEXT NOT NULL, task TEXT NOT NULL, id TEXT NOT NULL,
          author TEXT NOT NULL, created TEXT NOT NULL, pins TEXT NOT NULL, png BLOB NOT NULL,
          PRIMARY KEY(repository, board, task, id));
        """;

    private SqliteCommand CaptureCommand(string query, string repository, string board, string task)
    {
        var command = Command(query);
        command.Parameters.AddWithValue("$repository", repository);
        command.Parameters.AddWithValue("$board", board);
        command.Parameters.AddWithValue("$task", task);
        return command;
    }

    private const string CaptureScope = "repository=$repository AND board=$board AND task=$task";

    public async Task<bool> SaveCaptureAsync(string repository, string board, string task, string id, string author, CaptureUpload capture, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var existing = CaptureCommand($"SELECT 1 FROM task_captures WHERE {CaptureScope} AND id=$id", repository, board, task);
            existing.Parameters.AddWithValue("$id", id);
            if (existing.ExecuteScalar() is not null) return true;
            using var insert = CaptureCommand($"""
                INSERT INTO task_captures(repository,board,task,id,author,created,pins,png)
                SELECT $repository,$board,$task,$id,$author,$created,$pins,$png
                WHERE (SELECT count(*) FROM task_captures WHERE {CaptureScope}) < 16
                """, repository, board, task);
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$author", author);
            insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
            insert.Parameters.AddWithValue("$pins", JsonSerializer.Serialize(capture.Pins));
            insert.Parameters.AddWithValue("$png", capture.Png);
            return insert.ExecuteNonQuery() == 1;
        }
        finally { _gate.Release(); }
    }

    public async Task<List<TaskCapture>> ListCapturesAsync(string repository, string board, string task, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var command = CaptureCommand($"SELECT id,author,created,pins FROM task_captures WHERE {CaptureScope} ORDER BY created,id", repository, board, task);
            using var rows = command.ExecuteReader();
            List<TaskCapture> result = [];
            while (rows.Read())
                result.Add(new(rows.GetString(0), rows.GetString(1), DateTimeOffset.Parse(rows.GetString(2), System.Globalization.CultureInfo.InvariantCulture),
                    JsonSerializer.Deserialize<CapturePin[]>(rows.GetString(3))!));
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<byte[]?> CaptureImageAsync(string repository, string board, string task, string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var command = CaptureCommand($"SELECT png FROM task_captures WHERE {CaptureScope} AND id=$id", repository, board, task);
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteScalar() as byte[];
        }
        finally { _gate.Release(); }
    }
}
