using System.Text;
using System.Text.Json;
using Devolutions.Terminal.Core;

namespace Devolutions.Terminal.NetWasm;

/// <summary>
/// Serializes a terminal snapshot without reflection, so it compiles under
/// NetWasm's closed-world model. Shared by the dt-vt command and the JS module.
/// </summary>
internal static class TerminalSnapshotJson
{
    public static string Write(TerminalSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var buffer = snapshot.Buffer;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("columns", buffer.Columns);
            writer.WriteNumber("rows", buffer.Rows);
            writer.WriteString("title", snapshot.Title);
            if (snapshot.WorkingDirectory is { } cwd)
            {
                writer.WriteString("workingDirectory", cwd);
            }
            else
            {
                writer.WriteNull("workingDirectory");
            }

            writer.WriteBoolean("alternateBuffer", snapshot.AlternateBufferActive);
            writer.WriteNumber("historyCount", buffer.HistoryCount);

            writer.WriteStartObject("cursor");
            writer.WriteNumber("row", buffer.CursorY);
            writer.WriteNumber("column", buffer.CursorX);
            writer.WriteBoolean("visible", snapshot.CursorVisible);
            writer.WriteEndObject();

            writer.WriteStartObject("modes");
            writer.WriteBoolean("applicationCursorKeys", snapshot.ApplicationCursorKeys);
            writer.WriteBoolean("bracketedPaste", snapshot.BracketedPaste);
            writer.WriteBoolean("mouseTracking", snapshot.MouseTracking);
            writer.WriteBoolean("sgrMouse", snapshot.SgrMouse);
            writer.WriteBoolean("autoWrap", snapshot.AutoWrap);
            writer.WriteBoolean("insertMode", snapshot.InsertMode);
            writer.WriteBoolean("reverseVideo", snapshot.ReverseVideo);
            writer.WriteEndObject();

            writer.WriteStartArray("lines");
            foreach (var line in buffer.Lines)
            {
                writer.WriteStartObject();
                writer.WriteString("text", TerminalBufferExport.GetLineText(line.Cells).TrimEnd());
                writer.WriteBoolean("wrapped", line.Wrapped);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }
}
