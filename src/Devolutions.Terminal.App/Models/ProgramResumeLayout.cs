using Devolutions.Terminal.Core;

namespace Devolutions.Terminal.App.Models;

// Maps OSC 7577 records to and from the saved window layout.
public static class ProgramResumeLayout
{
    public const int MaximumAttemptedRecords = 64;

    public static ProgramResumeDescriptor? ToDescriptor(TerminalProgramResumeRecord? record) =>
        record is null || record.Arguments.Count == 0
            ? null
            : new ProgramResumeDescriptor
            {
                Arguments = [.. record.Arguments],
                WorkingDirectory = record.WorkingDirectory,
                WorkingDirectoryFromReport = record.WorkingDirectoryFromReport,
                IsFirstProcess = record.IsFirstProcess,
                User = Environment.UserName,
            };

    // Only the user that accepted the report may resume it, and a saved
    // record must still meet the rules a report had to meet.
    public static bool CanResume(ProgramResumeDescriptor? descriptor) =>
        descriptor is { Arguments.Count: > 0 and <= TerminalProgramResumeStore.MaximumArguments } &&
        descriptor.Id != Guid.Empty &&
        string.Equals(descriptor.User, Environment.UserName, StringComparison.Ordinal) &&
        descriptor.Arguments.All(static argument => argument is not null && !argument.Any(IsControl)) &&
        descriptor.Arguments[0].Length > 0 &&
        descriptor.Arguments[0][0] != '-' &&
        (descriptor.WorkingDirectory is null ||
         (TerminalProgramResumeStore.IsAbsolutePath(descriptor.WorkingDirectory) &&
          !descriptor.WorkingDirectory.Any(IsControl)));

    public static TerminalProgramResumeRecord ToRecord(ProgramResumeDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return new TerminalProgramResumeRecord(
            ProcessId: 0,
            Arguments: [.. descriptor.Arguments],
            WorkingDirectory: descriptor.WorkingDirectory,
            WorkingDirectoryFromReport: descriptor.WorkingDirectoryFromReport,
            IsFirstProcess: descriptor.IsFirstProcess,
            Depth: 0,
            OwnerStartTime: null,
            ReportTime: 0,
            Sequence: 0);
    }

    private static bool IsControl(char character) =>
        character < 0x20 || character is >= '\u007f' and <= '\u009f';
}
