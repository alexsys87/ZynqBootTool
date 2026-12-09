using System.Reflection;
using System.Text;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Cli;

/// <summary>Output streams of one run; tests replace them.</summary>
public sealed class CliContext
{
    public TextWriter Out { get; init; } = Console.Out;

    public TextWriter Err { get; init; } = Console.Error;
}

/// <summary>A subcommand: "zynqboottool-cli &lt;name&gt; ...".</summary>
public abstract class Command
{
    internal static readonly OptionSpec Help = new(new[] { "-h", "--help" }, null, "show this help");

    public abstract string Name { get; }

    public abstract string Summary { get; }

    public abstract string Arguments { get; }

    public virtual string Details => "";

    public abstract IReadOnlyList<OptionSpec> Options { get; }

    public abstract int Execute(ParsedArgs args, CliContext ctx);

    public string HelpText()
    {
        var sb = new StringBuilder();
        sb.Append("usage: ").Append(Cli.ToolName).Append(' ').Append(Name).Append(" [options] ").Append(Arguments).Append('\n');
        sb.Append('\n').Append(Summary).Append('\n');
        if (Details.Length > 0)
        {
            sb.Append('\n').Append(Details.TrimEnd()).Append('\n');
        }

        sb.Append("\noptions:\n");
        var all = Options.Append(Help).ToList();
        int width = Math.Min(28, all.Max(o => o.Synopsis.Length)) + 2;
        foreach (var o in all)
        {
            string syn = o.Synopsis;
            if (syn.Length >= width)
            {
                sb.Append("  ").Append(syn).Append('\n').Append(' ', width + 2);
            }
            else
            {
                sb.Append("  ").Append(syn.PadRight(width));
            }

            sb.Append(o.Help).Append('\n');
        }

        return sb.ToString();
    }
}

/// <summary>Entry point: subcommands, or bootgen-style options (-arch, -image, -o, -w, -read).</summary>
public static class Cli
{
    public const string ToolName = "zynqboottool-cli";

    public static readonly IReadOnlyList<Command> Commands = new Command[]
    {
        new BuildCommand(),
        new InfoCommand(),
        new ListCommand(),
        new CheckCommand(),
        new UnpackCommand(),
        new ExtractCommand(),
        new ReplaceCommand(),
        new AddCommand(),
        new RemoveCommand(),
        new DtsCommand(),
        new DtbCommand(),
        new BootargsCommand(),
        new CompareCommand(),
        new VerifyCommand(),
        new SignCommand(),
    };

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static int Run(string[] args, CliContext? ctx = null)
    {
        ctx ??= new CliContext();
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help" or "-help")
        {
            if (args.Length > 1 && Find(args[1]) is { } c)
            {
                ctx.Out.Write(c.HelpText());
                return 0;
            }

            ctx.Out.Write(GeneralHelp());
            return args.Length == 0 ? 2 : 0;
        }

        if (args[0] is "--version" or "-version")
        {
            ctx.Out.WriteLine($"{ToolName} {Version}");
            return 0;
        }

        // bootgen compatibility: options with a single dash at the start select the bootgen syntax.
        if (args[0].StartsWith('-') && !args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return Guard(ctx, () => BootgenMode.Run(args, ctx), BootgenMode.Usage);
        }

        var command = Find(args[0]);
        if (command is null)
        {
            ctx.Err.WriteLine($"{ToolName}: unknown command '{args[0]}'");
            ctx.Err.Write(GeneralHelp());
            return 2;
        }

        var rest = args.Skip(1).ToArray();
        if (rest.Contains("-h") || rest.Contains("--help"))
        {
            ctx.Out.Write(command.HelpText());
            return 0;
        }

        return Guard(ctx, () => command.Execute(ParsedArgs.Parse(rest, command.Options), ctx), command.HelpText());
    }

    private static Command? Find(string name) => Commands.FirstOrDefault(c => c.Name == name);

    private static int Guard(CliContext ctx, Func<int> action, string usage)
    {
        try
        {
            return action();
        }
        catch (UsageException ex)
        {
            ctx.Err.WriteLine($"{ToolName}: {ex.Message}");
            ctx.Err.WriteLine();
            ctx.Err.Write(usage);
            return 2;
        }
        catch (Exception ex) when (ex is CliException or BootImageException or IOException or UnauthorizedAccessException
                                       or ItbEditor.Core.Fdt.FdtException or NotSupportedException or InvalidDataException)
        {
            ctx.Err.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    public static string GeneralHelp()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInvariant($"{ToolName} {Version} — Xilinx Zynq-7000 / Zynq UltraScale+ boot images (BOOT.BIN)\n\n"));
        sb.Append("usage:\n");
        sb.Append(CultureInvariant($"  {ToolName} <command> [options] [arguments]\n"));
        sb.Append(CultureInvariant($"  {ToolName} -arch zynq|zynqmp -image boot.bif -o BOOT.BIN [-w on]   (bootgen syntax)\n"));
        sb.Append(CultureInvariant($"  {ToolName} -arch zynqmp -read BOOT.BIN\n"));
        sb.Append(CultureInvariant($"  {ToolName} -arch zynq -image bit.bif -process_bitstream bin\n\n"));
        sb.Append("commands:\n");
        foreach (var c in Commands)
        {
            sb.Append("  ").Append(c.Name.PadRight(10)).Append(c.Summary).Append('\n');
        }

        sb.Append(CultureInvariant($"\n'{ToolName} <command> --help' describes a command. Exit codes: 0 ok, 1 error, 2 wrong usage.\n"));
        return sb.ToString();
    }

    private static string CultureInvariant(FormattableString s) => FormattableString.Invariant(s);
}
