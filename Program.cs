using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;
using System.Reflection.Metadata;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
var app = builder.Build();
app.UseCors();

// ─── Live endpoint (debounced from frontend while typing) ─────────────────────
// Returns AST + both IL modes. Fast — no assembly, no disk writes.
// POST /pipeline/live  { "source": "..." }
app.MapPost("/pipeline/live", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();
    var json = System.Text.Json.JsonDocument.Parse(body);
    var source = json.RootElement.GetProperty("source").GetString() ?? "";
    var result = PipelineService.ProcessLive(source);
    return Results.Json(result);
});

// ─── Full endpoint (manual Ctrl+S trigger) ───────────────────────────────────
// Returns everything including native assembly. Slower — writes temp files to disk
// so objdump can disassemble the native code.
// POST /pipeline/full  { "source": "..." }
app.MapPost("/pipeline/full", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();
    var json = System.Text.Json.JsonDocument.Parse(body);
    var source = json.RootElement.GetProperty("source").GetString() ?? "";
    var result = await PipelineService.ProcessFull(source);
    return Results.Json(result);
});

app.Run("http://0.0.0.0:5050");

// ─── Pipeline Service ─────────────────────────────────────────────────────────
static class PipelineService
{
    // Standard references every C# program needs to compile
    private static readonly MetadataReference[] References =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(
            System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!,
                "System.Runtime.dll")),
    ];

    // ── LIVE: called on every debounced keystroke ─────────────────────────────
    // Returns AST + debug IL + release IL. All in-memory, no disk I/O.
    // Debug IL  = what you normally see, includes nops and extra locals for debugger
    // Release IL = optimizer enabled, redundant instructions removed, closer to
    //              what the JIT actually works with in production
    public static object ProcessLive(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var astText = BuildAstText(syntaxTree);

        // Debug compilation — OptimizationLevel.Debug
        // This is what `dotnet run` uses by default
        var debugResult = Compile(source, OptimizationLevel.Debug);
        if (!debugResult.success)
            return new { ast = astText, ilDebug = "", ilRelease = "", annotatedIl = "", assembly = "", errors = debugResult.errors };

        var (rawDebug, annotated) = DisassembleIL(debugResult.bytes!);

        // Release compilation — OptimizationLevel.Release
        // Same source, but Roslyn tells the JIT it can optimize aggressively.
        // Compare the two IL outputs — notice nops disappear, locals collapse,
        // and some operations get reordered or eliminated entirely.
        var releaseResult = Compile(source, OptimizationLevel.Release);
        var rawRelease = releaseResult.success
            ? DisassembleIL(releaseResult.bytes!).raw
            : "// Release compilation failed";

        return new
        {
            ast = astText,
            ilDebug = rawDebug,
            ilRelease = rawRelease,
            annotatedIl = annotated,
            assembly = "",   // empty until full compile triggered
            errors = debugResult.errors
        };
    }

    // ── FULL: called on Ctrl+S ────────────────────────────────────────────────
    // Same as live but also produces native assembly by writing to a temp dir,
    // running `dotnet publish` with ReadyToRun (AOT-like) and then objdump.
    // ReadyToRun pre-JITs the IL into native code at publish time so we can
    // disassemble it without needing to attach to a running process.
    public static async Task<object> ProcessFull(string source)
    {
        // First get all the live data
        var live = (dynamic)ProcessLive(source);

        // Then attempt native assembly extraction
        var asmText = await ExtractNativeAssembly(source);

        return new
        {
            ast        = (string)live.ast,
            ilDebug    = (string)live.ilDebug,
            ilRelease  = (string)live.ilRelease,
            annotatedIl = (string)live.annotatedIl,
            assembly   = asmText,
            errors     = (List<string>)live.errors
        };
    }

    // ── Compiler helper ───────────────────────────────────────────────────────
    // Compiles source to a MemoryStream at the requested optimization level.
    // Returns success flag, error list, and the raw assembly bytes.
    private static (bool success, List<string> errors, byte[]? bytes) Compile(
        string source, OptimizationLevel level)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var options = new CSharpCompilationOptions(
            OutputKind.ConsoleApplication,
            optimizationLevel: level);   // ← this is the only difference between debug/release

        var compilation = CSharpCompilation.Create("UserCode", [syntaxTree], References, options);

        using var ms = new MemoryStream();
        var result = compilation.Emit(ms);

        var errors = result.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.GetMessage())
            .ToList();

        return result.Success
            ? (true, errors, ms.ToArray())
            : (false, errors, null);
    }

    // ── AST Builder ───────────────────────────────────────────────────────────
    // Walks the Roslyn syntax tree and builds an indented text representation.
    // We skip trivia (whitespace tokens) to keep it readable.
    private static string BuildAstText(SyntaxTree tree)
    {
        var sb = new StringBuilder();
        WalkNode(tree.GetRoot(), sb, 0);
        return sb.ToString();
    }

    private static void WalkNode(SyntaxNode node, StringBuilder sb, int depth)
    {
        var indent = new string(' ', depth * 2);
        // The Kind() tells you what type of syntax node this is
        // e.g. ClassDeclaration, MethodDeclaration, InvocationExpression
        sb.AppendLine($"{indent}[{node.Kind()}]");

        foreach (var child in node.ChildNodesAndTokens())
        {
            if (child.IsNode)
            {
                WalkNode(child.AsNode()!, sb, depth + 1);
            }
            else
            {
                // Tokens are the leaf nodes — actual keywords, identifiers, literals
                var token = child.AsToken();
                if (!string.IsNullOrWhiteSpace(token.ValueText))
                {
                    sb.AppendLine($"{indent}  \"{token.ValueText}\" ({token.Kind()})");
                }
            }
        }
    }

    // ── IL Disassembler ───────────────────────────────────────────────────────
    private static (string raw, string annotated) DisassembleIL(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var peFile = new PEFile("UserCode.dll", ms);
        var output = new PlainTextOutput();
        var disassembler = new ReflectionDisassembler(output, default);
        disassembler.WriteModuleContents(peFile);
        var raw = output.ToString() ?? "";
        var annotated = AnnotateIL(raw);
        return (raw, annotated);
    }

    // ── Native Assembly Extractor ─────────────────────────────────────────────
    // Strategy: write the compiled .dll to a temp folder, then use `dotnet-sos`
    // or crossgen2 to AOT-compile it, then objdump the result.
    // This gives us real x86/ARM native instructions — what the CPU actually runs.
    //
    // Why not just attach to the process and dump JIT output?
    // Because the JIT compiles lazily — a method isn't compiled until it's called.
    // AOT (crossgen2/ReadyToRun) pre-compiles everything so we can inspect it
    // statically without needing to run the code.
    private static async Task<string> ExtractNativeAssembly(string source)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "cspipeline_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(tempDir);

            // Write a minimal project so dotnet can compile it properly
            var projectXml = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net8.0</TargetFramework>
                    <PublishReadyToRun>true</PublishReadyToRun>
                    <TieredCompilation>false</TieredCompilation>
                  </PropertyGroup>
                </Project>
                """;

            await File.WriteAllTextAsync(Path.Combine(tempDir, "Program.cs"), source);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "UserCode.csproj"), projectXml);

            // dotnet publish with ReadyToRun = crossgen2 will AOT-compile the IL
            // to native code for the current platform (x64 on dev, ARM on Pi)
            var publishResult = await RunProcess("dotnet",
                $"publish \"{tempDir}\" -c Release -o \"{tempDir}/out\" --nologo -v q",
                tempDir);

            if (!string.IsNullOrEmpty(publishResult.error) && publishResult.exitCode != 0)
                return $"// Assembly extraction failed during publish:\n// {publishResult.error}";

            // Find the compiled dll
            var dll = Path.Combine(tempDir, "out", "UserCode.dll");
            if (!File.Exists(dll))
                return "// Could not find published dll. Ensure dotnet SDK is installed.";

            // objdump disassembles the native binary
            // -d = disassemble executable sections
            // -M intel = use Intel syntax (more readable than AT&T)
            // --no-show-raw-insn = skip the raw hex bytes, just show instructions
            var dumpResult = await RunProcess("objdump",
                $"-d -M intel --no-show-raw-insn \"{dll}\"",
                tempDir);

            if (dumpResult.exitCode != 0 || string.IsNullOrWhiteSpace(dumpResult.output))
            {
                // objdump not available — try dotnet-dump as fallback
                return "// objdump not found. Install binutils:\n" +
                       "//   Windows: choco install binutils  (or use WSL)\n" +
                       "//   Linux/Pi: sudo apt install binutils\n" +
                       "//   Mac: brew install binutils\n\n" +
                       "// Once installed, Ctrl+S will show native x86/ARM assembly here.";
            }

            // Return raw output so we can see the actual Windows objdump format.
            // Once we know the section header format we can re-add smart filtering.
            var header = "// Native x86-64 Assembly (ReadyToRun / AOT compiled)\n// This is what the CPU actually executes.\n\n";
            return header + dumpResult.output;
        }
        catch (Exception ex)
        {
            return $"// Assembly extraction error: {ex.Message}";
        }
        finally
        {
            // Always clean up temp files
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // Filter the objdump output to the most relevant sections
    // objdump produces a lot of runtime boilerplate — we want user code sections
    private static string FilterAssemblyOutput(string raw)
    {
        var lines = raw.Split('\n');
        var sb = new StringBuilder();
        sb.AppendLine("// Native x86-64 Assembly (ReadyToRun / AOT compiled)");
        sb.AppendLine("// This is what the CPU actually executes.");
        sb.AppendLine("// Each instruction is a real hardware operation.");
        sb.AppendLine();

        bool inSection = false;
        int blankCount = 0;

        foreach (var line in lines)
        {
            // Section headers like <Program.Main> or <Program.Add>
            if (line.Contains("<") && line.Contains(">") && line.EndsWith(":"))
            {
                inSection = true;
                blankCount = 0;
                sb.AppendLine();
                sb.AppendLine(line);
                continue;
            }

            if (!inSection) continue;

            if (string.IsNullOrWhiteSpace(line))
            {
                blankCount++;
                if (blankCount > 1) inSection = false;
                else sb.AppendLine();
            }
            else
            {
                blankCount = 0;
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }

    // ── Process runner helper ─────────────────────────────────────────────────
    private static async Task<(string output, string error, int exitCode)> RunProcess(
        string cmd, string args, string workDir)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(cmd, args)
            {
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (stdout, stderr, proc.ExitCode);
        }
        catch (Exception ex)
        {
            return ("", ex.Message, -1);
        }
    }

    // ── IL Annotator ──────────────────────────────────────────────────────────
    // For each line of IL, we check if it starts with a known opcode and append
    // a comment explaining what that instruction does at the CPU/stack level.
    // The CLR is a "stack machine" — most instructions push/pop a value stack.
    private static string AnnotateIL(string il)
    {
        var annotations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // ── Stack manipulation ──
            ["ldarg.0"]   = "// push argument 0 onto stack (often 'this')",
            ["ldarg.1"]   = "// push argument 1 onto stack",
            ["ldarg.2"]   = "// push argument 2 onto stack",
            ["ldloc.0"]   = "// push local variable 0 onto stack",
            ["ldloc.1"]   = "// push local variable 1 onto stack",
            ["ldloc.2"]   = "// push local variable 2 onto stack",
            ["stloc.0"]   = "// pop stack → store in local variable 0",
            ["stloc.1"]   = "// pop stack → store in local variable 1",
            ["stloc.2"]   = "// pop stack → store in local variable 2",
            ["ldc.i4.0"]  = "// push integer constant 0",
            ["ldc.i4.1"]  = "// push integer constant 1",
            ["ldc.i4.s"]  = "// push small integer constant (1 byte)",
            ["ldc.i4"]    = "// push integer constant (4 bytes)",
            ["ldstr"]     = "// push string literal onto stack",
            ["ldnull"]    = "// push null onto stack",
            ["dup"]       = "// duplicate top of stack",
            ["pop"]       = "// discard top of stack",
            // ── Arithmetic ──
            ["add"]       = "// pop two values, push their sum",
            ["sub"]       = "// pop two values, push their difference",
            ["mul"]       = "// pop two values, push their product",
            ["div"]       = "// pop two values, push quotient",
            ["rem"]       = "// pop two values, push remainder (modulo)",
            ["neg"]       = "// negate top of stack",
            // ── Comparison / branching ──
            ["ceq"]       = "// compare equal — push 1 if equal, 0 if not",
            ["cgt"]       = "// compare greater-than — push 1 if true",
            ["clt"]       = "// compare less-than — push 1 if true",
            ["br"]        = "// unconditional jump to label",
            ["br.s"]      = "// unconditional short jump to label",
            ["brfalse"]   = "// jump if top of stack is false/null/zero",
            ["brfalse.s"] = "// short jump if false/null/zero",
            ["brtrue"]    = "// jump if top of stack is true/non-null",
            ["brtrue.s"]  = "// short jump if true/non-null",
            ["blt"]       = "// jump if less than",
            ["bge"]       = "// jump if greater than or equal",
            ["bgt"]       = "// jump if greater than",
            ["ble"]       = "// jump if less than or equal",
            // ── Method calls ──
            ["call"]      = "// call a static method directly",
            ["callvirt"]  = "// call a virtual/instance method (respects overrides)",
            ["ret"]       = "// return from method — pops return value if any",
            ["newobj"]    = "// allocate new object, call its constructor",
            // ── Fields / properties ──
            ["ldfld"]     = "// push value of an instance field",
            ["stfld"]     = "// pop value → store in instance field",
            ["ldsfld"]    = "// push value of a static field",
            ["stsfld"]    = "// pop value → store in static field",
            // ── Type operations ──
            ["box"]       = "// wrap value type in a heap object (boxing)",
            ["unbox"]     = "// extract value from boxed object",
            ["castclass"] = "// cast object to type, throws if invalid",
            ["isinst"]    = "// test if object is instance of type",
            ["initobj"]   = "// zero-initialize a value type",
            ["nop"]       = "// no operation — placeholder, used for debug points",
        };

        var sb = new StringBuilder();
        foreach (var line in il.Split('\n'))
        {
            var trimmed = line.TrimStart();
            var matched = false;

            foreach (var (opcode, comment) in annotations)
            {
                // Match opcode at start of trimmed line (with space/end after)
                if (trimmed.StartsWith(opcode, StringComparison.OrdinalIgnoreCase) &&
                    (trimmed.Length == opcode.Length || trimmed[opcode.Length] == ' ' || trimmed[opcode.Length] == '\r'))
                {
                    sb.AppendLine($"{line}  {comment}");
                    matched = true;
                    break;
                }
            }

            if (!matched) sb.AppendLine(line);
        }

        return sb.ToString();
    }
}
