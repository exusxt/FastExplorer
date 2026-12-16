# Building FastExplorer

Everything below has been run end-to-end on Windows; copy the commands as-is.

## Prerequisites

| Tool | Needed for | Notes |
|---|---|---|
| .NET 10 SDK | app, tools, bench | `global.json` pins the SDK version |
| CMake ≥ 3.20 | native engine | `cmake --version` |
| C++20 toolchain | native engine | Visual Studio 2022 (MSVC) **or** MinGW-w64 + Ninja (also works) |

## 1. Native copy engine

```powershell
# MinGW-w64 + Ninja (verified):
cmake -S src/FastExplorer.Engine.Native -B out/engine -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build out/engine

# or Visual Studio 2022 (primary target, see CMakeLists.txt):
cmake -S src/FastExplorer.Engine.Native -B out/engine -G "Visual Studio 17 2022" -A x64
cmake --build out/engine --config Release
```

Output: `out/engine/bin/FastExplorer.Engine.exe`.

## 2. Application

```powershell
dotnet build src/FastExplorer.App/FastExplorer.csproj -c Release
```

Output: `src/FastExplorer.App/bin/Release/net10.0-windows/FastExplorer.exe`.

If `out/engine/bin/FastExplorer.Engine.exe` exists, the build copies it to
`bin/<Configuration>/net10.0-windows/engine/FastExplorer.Engine.exe` so the exe
runs from any folder. Without that file the app still builds and still finds the
engine through the repo fallback (`out/engine/bin` while inside a checkout), and
reports "Copy engine not found" otherwise.

## 3. Run

```powershell
src\FastExplorer.App\bin\Release\net10.0-windows\FastExplorer.exe
```

## Tests and tools

```powershell
# engine protocol smoke test (2,000 small files; optional engine path argument)
dotnet run --project tools/EngineSmoke -- out\engine\bin\FastExplorer.Engine.exe

# headless UI probe: renders details/grid PNGs and runs a real copy job
dotnet run --project tools/UiProbe -- artifacts\probe light

# copy-strategy benchmark harness
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick
```

Design and evidence live in [`COPY-ENGINE.md`](COPY-ENGINE.md) and
[`BENCHMARK-RESULTS.md`](BENCHMARK-RESULTS.md).