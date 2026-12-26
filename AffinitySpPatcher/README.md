# Affinity Analytics Patch

> Stops Affinity's non-opt-out analytics upload at load time, without modifying
> or renaming any file that ships with Affinity.

Affinity 3.x uses Snowplow to process its analytics, and the analytics are always sent regardless of the consent set in Affinity's client - i.e., patching the managed assembly isn't enough as the analytics processing is handled in `libacs`.

One way around this is to patch the native code at runtime, and to keep this clean, we can just utilize namazso's [Universal DLL Patcher](https://github.com/namazso/dll-universal-patcher) instead of having to patch the on-disk `libacs` every time and screwing up the Authenticode.

## Install

AffinityPatcher installs the patch by itself when it patches an Affinity 3.x directory (pass `--no-analytics-patch` to skip it): it copies `dll_universal_patcher.dll` and `patches.toml` from its own folder into the directory containing `Affinity.exe` and runs `dll-proxy-generator.exe` to create `mscms.dll` there.
- `dll-proxy-generator.exe` needs the Microsoft Visual C++ Redistributable (x64).
- When these files are not next to the patcher (a release without the analytics patch), this step is skipped with a note.

To install by hand, copy `dll_universal_patcher.dll` and `patches.toml` into that directory and generate `mscms.dll` as shown under "Proxy generation".
- `dll_universal_patcher.dll` must be release 2.x, which reads `patches.toml`.

To uninstall, delete `mscms.dll`, `dll_universal_patcher.dll` and `patches.toml`.

It is recommended that you also remove the `%APPDATA%\Affinity\Common\3.0\sp.db` and its `-wal` sidecar as well upon installation to clear previously unflushed events.

## How it works

The patcher writes a single `0xC3` (`ret`) over the entry of `Affinity::CloudServices::Analytics::Emitter::DispatchSnowplowSelfDescribingEvent` in `libacs.dll`, in memory, as the module loads.

A second patch writes `ret` over the entry of `snowplow::Emitter::start`, also in `libacs.dll`. The thread that uploads the stored queue (`sp.db`) is then never started, so events queued before the patch was installed are not sent either.

A third patch is in `libcrashpad.dll`: `Crashpad::CrashHandler::SetUploadsEnabled` always passes `false`, which keeps `crashpad_handler.exe` from uploading dumps even where the managed upload policy patch is missing.

If a pattern does not match exactly once, the patcher shows a "DLL Universal Patcher failed!" dialog that names the patch and ends the process, so Affinity never runs half patched.

## After an Affinity update

Future updates with Affinity's installer may remove the installed patches - run AffinityPatcher again after updating.

To check the patterns against a new build before starting it:

```
python verify_patch.py "<APP_DIR>"
```

Each pattern must match exactly once and, where the function is exported, land on its entry. The script needs Python 3.11 or later and `pefile`. Checked against Affinity 3.3.4.

## Proxy generation

To regenerate the proxy, with `<APP_DIR>` as the directory holding `Affinity.exe`:

```
dll-proxy-generator.exe ^
    --import-dll "dll_universal_patcher.dll" --import "dummy" ^
    -o "<APP_DIR>\mscms.dll" ^
    "C:\Windows\System32\mscms.dll"
```

`-p` is omitted on purpose. It defaults to the same file in `System32`, which is the forwarding target wanted here.

## Limitations

The Snowplow tracker and local session bookkeeping are still created, and `sess.db` still gets a session row. Nothing is transmitted, because nothing is ever dispatched, but that local state exists.

A persistent `urn:affinitycloud:anon-device:<id>` identifier survives deletion of `sp.db`, `sess.db` and `cs.dat`. It is not stored: `libacs.dll` computes it on every run from the `Machine ID` value under `HKLM\SOFTWARE\Serif\Affinity`, or from `%ProgramData%\Affinity\Common\sysid` when that value is absent. The patch keeps it from being sent with analytics, but the same machine ID is also sent as a header on Affinity's other API requests, which this patch does not touch.

Crash reporting is handled by AffinityPatcher itself rather than by this patch: the crash report upload policy is set to never, which keeps `crashpad_handler.exe` from uploading dumps, and the managed crash report client (`Backtrace.dll`) is patched so that it stores and sends nothing. `crashpad_handler.exe` still runs as its own process and keeps dumps locally.

## License

The files written for this kit (`patches.toml`, `verify_patch.py` and this document) are part of AffinityPatcher and carry its MIT license.

`dll_universal_patcher.dll` and `dll-proxy-generator.exe` are by namazso, under the BSD Zero Clause License (0BSD).

`mscms.dll` is output from that generator. It holds export forwarder stubs naming the Windows `mscms.dll` entry points and contains no Microsoft code.
