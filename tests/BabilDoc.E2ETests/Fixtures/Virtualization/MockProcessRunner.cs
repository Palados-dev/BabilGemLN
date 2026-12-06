namespace BabilDoc.E2ETests.Fixtures.Virtualization;

using System;
using System.Collections.Generic;

/// <summary>
/// Virtualizes external CLI process execution (e.g. LibreOffice headless PDF export, Node.js daemons).
/// Records executed arguments and verifies command-line contracts without spawning external processes.
/// </summary>
public interface IProcessRunner
{
    int Run(string fileName, string arguments, string workingDirectory, out string standardOutput, out string standardError);
}

public sealed class MockProcessRunner : IProcessRunner
{
    public List<ExecutedCommand> ExecutedCommands { get; } = new();
    public int ExitCodeToReturn { get; set; } = 0;
    public string OutputToReturn { get; set; } = "OK";
    public string ErrorToReturn { get; set; } = "";
    public Action<string, string>? OnExecute { get; set; }

    public int Run(string fileName, string arguments, string workingDirectory, out string standardOutput, out string standardError)
    {
        ExecutedCommands.Add(new ExecutedCommand(fileName, arguments, workingDirectory));
        OnExecute?.Invoke(fileName, arguments);

        standardOutput = OutputToReturn;
        standardError = ErrorToReturn;
        return ExitCodeToReturn;
    }
}

public sealed record ExecutedCommand(string FileName, string Arguments, string WorkingDirectory);
