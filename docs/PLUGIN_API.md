# FlashSearch WebAssembly plugin API

FlashSearch supports a versioned JSON contract for WebAssembly plugins. Calls are
executed by the existing per-action worker process, not by the WPF UI process.

## Package layout

Install one plugin in its own directory under
`%LocalAppData%\FlashSearch\Plugins` with a `plugin.json` manifest and the
module named by that manifest:

```text
Plugins/
  example-greeter/
    plugin.json
    greeter.wasm
```

```json
{
  "apiVersion": 1,
  "id": "example.greeter",
  "name": "Example Greeter",
  "version": "1.0.0",
  "description": "Returns a greeting.",
  "module": "greeter.wasm",
  "exports": [
    {
      "id": "greet",
      "function": "greet",
      "description": "Returns a JSON greeting for the supplied name."
    }
  ]
}
```

The selected export receives one JSON string and must return one JSON string.
Export IDs are stable API identifiers; the `function` value names the Wasm
export. Plugin responses are returned as JSON to the caller. The host currently
provides no application host functions. `WasmPluginCatalog` scans immediate
child directories, ignores reparse-point directories, reports invalid packages
independently, and caps a scan at 256 folders.

The app-side manager quarantines a plugin after three worker-reported invocation
failures in a rolling 60-second window. Quarantine stays in effect until an
explicit retry clears the in-memory breaker state. Cancellation, invalid caller
JSON, and worker startup failures do not count as plugin failures.

## Current runtime limits

- API version 1; 1–32 exports per plugin.
- Manifest: 64 KiB maximum. Module: 32 MiB maximum.
- Input and output: 256 KiB of characters each.
- Wasm memory: at most 512 pages (32 MiB).
- Fuel: 100,000 instructions per plugin instance.
- Call timeout: 1.5 seconds.
- WASI, host filesystem mounts, and allowed HTTP hosts are disabled.
- Worker process: 256 MiB process-memory limit; killed on cancellation/exit.

Only a regular `.wasm` file beside the manifest is accepted. Manifest and module
reparse points are rejected. This is an initial execution contract: UI
management, publisher trust, quarantine/circuit breaking, and runtime Windows
coverage remain open roadmap work. A Wasm plugin must not be treated as trusted
merely because it follows this manifest format.
