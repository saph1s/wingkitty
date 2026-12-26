using System.CommandLine;
using System.Reflection;
using WingKitty.Protocol.Models;

var rootCommand = new RootCommand("WingKitty CLI — publish, analyze, and manage corporate WinGet packages.");

var versionCommand = new Command("version", "Print CLI version and supported WinGet REST API versions.");
versionCommand.SetAction(_ =>
{
    var version = typeof(WinGetApiVersion).Assembly
                      .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                  ?? "0.1.0";

    Console.WriteLine($"wingkitty {version}");
    Console.WriteLine($"Supported WinGet API versions: {string.Join(", ", WinGetApiVersion.SupportedVersionStrings)}");
});

rootCommand.Subcommands.Add(versionCommand);

return await rootCommand.Parse(args).InvokeAsync();
