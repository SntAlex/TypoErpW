using System.Diagnostics;

namespace TypoErp.Tests;

public sealed class AdministratorSetupConsoleTests
{
    [Theory]
    [InlineData(false, "Создание администратора требует интерактивного терминала.")]
    [InlineData(true, "Команда --create-admin не принимает дополнительные аргументы.")]
    public async Task CommandRejectsRedirectedInputAndArgumentsWithoutStartingServer(
        bool extraArgument,
        string expected
    )
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--create-admin");
        if (extraArgument)
            start.ArgumentList.Add("sentinel-do-not-print");
        // This rejection path must work without any database configuration or connection.
        start.Environment.Remove("ConnectionStrings__App");
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        Assert.Equal(1, process.ExitCode);
        Assert.Empty(await output);
        Assert.Contains(expected, await errors);
        Assert.DoesNotContain("sentinel-do-not-print", await errors);
    }
}
