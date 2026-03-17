# C# Pipeline Explorer

Visualizes the full C# compilation pipeline in real time:
**Source → AST → IL → Annotated IL**

Write C#, hit Ctrl+S, and watch your code transform through each stage.

---

## Setup (Dev Machine)

### 1. Restore and run the backend

```bash
cd CSharpPipeline
dotnet restore
dotnet run
# API now running at http://localhost:5050
```

### 2. Open the frontend

Just open `index.html` in your browser — no build step, no npm.

```bash
# Mac/Linux
open index.html

# Or in VS Code: right-click index.html → Open with Live Server
# Or just drag it into Chrome/Edge
```

### 3. Write some C# and hit Ctrl+S

---

## Project Structure

```
CSharpPipeline/
├── Program.cs           # ASP.NET Core API + all pipeline logic
├── CSharpPipeline.csproj
└── index.html           # Frontend — CodeMirror editor + 4-panel grid
```

---

## How it works

| Stage | Technology | What you see |
|-------|-----------|--------------|
| Source | CodeMirror | Your C# with syntax highlighting |
| AST | Roslyn (`CSharpSyntaxTree.ParseText`) | The parse tree — structure without text |
| IL | ICSharpCode.Decompiler | Raw CIL instructions inside your .dll |
| Annotated IL | Custom annotator | IL + inline comments explaining each opcode |

The backend receives your source as JSON, runs it through each stage in memory
(no files written to disk), and returns all four outputs in one response.

---

## Things to try

- Write a `for` loop vs a `foreach` — compare the IL. They're different.
- Add a `string` concatenation with `+` vs `$""` interpolation — watch the IL change.
- Add a property vs a public field — see how the compiler generates getter/setter IL.
- Write a method that takes an `int` and one that takes an `object` — look for `box` opcode.
- Add `async`/`await` — the AST and IL will show the state machine the compiler generates.

---

## Pi deployment (when ready)

```bash
# On your Pi, install .NET 8
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0

# Copy the project over and run it the same way
dotnet restore && dotnet run

# Open index.html on any device on your network, change API url to:
# const API = 'http://raspberrypi.local:5050/pipeline';
```

### GPIO toggle switch wiring
- Connect your switch between **GPIO pin 17** and **GND**
- Run the included `gpio_listener.py` script (Python + RPi.GPIO)
- It sends a WebSocket message to the frontend when the switch is toggled
- Uncomment the WebSocket block at the bottom of `index.html`

---

## Next steps to extend this

1. **Add an Assembly panel** — capture JIT output with `dotnet-dump` or run under Mono
2. **Save snapshots** — store each compile's output to SQLite so you can diff changes over time
3. **Side-by-side diff** — highlight what changed in IL when you edit source
4. **Multi-file support** — handle projects with multiple classes
