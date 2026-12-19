# lablink

A short-lived, encrypted link from a phone to a desktop program, opened by a QR code.

1. The desktop program shows a QR code.
2. The phone app scans it and starts advertising over Bluetooth LE.
3. The desktop connects; both sides prove they hold the key that was in the QR code.
4. The phone sends messages (for example what it read off a slide's label); the desktop
   answers each one: accepted or refused, with a note.
5. The link closes: when either side is done, after a minute of silence, or when the code
   expires (five minutes unless the desktop asks otherwise).

No pairing, no account, no network. Whoever can see the screen can link; nobody else can read
or forge what crosses. The protocol is in [SPEC.md](SPEC.md).

## What is here

| Folder | What | State |
| --- | --- | --- |
| `core/` | The protocol, in Rust, with a C interface (`core/include/lablink.h`). It does no input or output. | Tested (7 tests) |
| `bindings/python/` | `lablink` for Python: sessions, messages, the QR picture (`lablink.qr`), the desktop's Bluetooth side (`lablink.ble`, on bleak). | Tested in memory and against a stand-in for bleak (5 tests). **Not yet run over real Bluetooth.** |
| `bindings/dotnet/LabLink/` | `LabLink` for .NET 8: sessions and messages. | Tested in memory (3 tests) |
| `bindings/dotnet/LabLink.Maui/` | The phone's Bluetooth side for a .NET MAUI Android app (`AndroidSender`). | **Written but never compiled or run**: the pipeline builds it apart from the rest, so a failure there holds nothing else back. |
| `test-vectors/` | A message both wrappers must read alike. | |

## Installing

Every version tag has a release on GitHub with ready-built packages:

| File | For |
| --- | --- |
| `lablink-<version>-py3-none-<platform>.whl` | Python 3.10 and later on Windows (x64), macOS (Apple silicon, Intel) and Linux (x64, arm64). The core is inside. |
| `LabLink.<version>.nupkg` | .NET 8 and later. The core for each of those platforms and for Android (arm64, arm, x64) is inside. |
| `LabLink.Maui.<version>.nupkg` | The phone's Bluetooth side, for .NET 10 Android and MAUI apps. |
| `lablink-native-<version>.zip` | The core libraries alone, with the C header. |

Python, with pip (take the wheel for your platform):

    pip install "lablink[ble,qr] @ https://github.com/tshanebuckley/lablink/releases/download/v0.1.1/lablink-0.1.1-py3-none-win_amd64.whl"

Python, in a pixi project (one line per platform the project is solved for):

    [target.win-64.pypi-dependencies]
    lablink = { url = "https://github.com/tshanebuckley/lablink/releases/download/v0.1.1/lablink-0.1.1-py3-none-win_amd64.whl" }
    [target.osx-arm64.pypi-dependencies]
    lablink = { url = "https://github.com/tshanebuckley/lablink/releases/download/v0.1.1/lablink-0.1.1-py3-none-macosx_11_0_arm64.whl" }
    [target.linux-64.pypi-dependencies]
    lablink = { url = "https://github.com/tshanebuckley/lablink/releases/download/v0.1.1/lablink-0.1.1-py3-none-manylinux2014_x86_64.manylinux_2_17_x86_64.whl" }

.NET: put the two `.nupkg` files in a folder, name it as a package source
(`dotnet nuget add source <folder> -n lablink`), then `dotnet add package LabLink.Maui`.

## Building

The pipeline in `.github/workflows/build.yml` does all of it on every push: tests the core, the
wheel and the .NET wrapper on Windows, macOS and Linux, builds the rest, and on a tag `v<version>`
publishes the release. To release: set the version (`python scripts/version.py` says where and
checks the places agree), push, then `git tag v0.1.1 && git push origin v0.1.1`.

By hand, the core needs [Rust](https://rustup.rs): `./build.sh` (or `.\build.ps1` on Windows)
tests it, builds it and copies the library into the Python package. Add `android` to also build
the phone's libraries with `cargo ndk` (into `bindings/dotnet/LabLink/natives/`).

    cd bindings/python && pip install -e .[ble,qr] && pytest
    cd bindings/dotnet/LabLink.Tests && dotnet test     # after ./build.sh
    python scripts/wheel.py core/target/release/lablink_core.dll win_amd64     # a wheel

## The desktop (Python)

```python
import lablink, lablink.qr, lablink.ble

session = lablink.Session.receiver("recap", ["recap.metadata"])
show(lablink.qr.png(session.qr_text))            # PNG bytes

async def decide(message):                       # ask the person, then answer
    doc = message.document()                     # doc.kind, doc.fields, doc.docs
    return True, "applied to img07.tif"

async for event in lablink.ble.receive(session, on_message=decide):
    ...                                          # Connected, Message, Closed
```

## The phone (.NET MAUI, Android)

```csharp
var link = new AndroidSender(context, Session.Sender(scannedQrText));
link.Connected += () => link.Send(
    new Document("recap.metadata") { Description = "Slide metadata scanned at the microscope." }
        .Add("viral_strain", "KOS", "Virus strain the culture was infected with.")
        .Add("moi", 1, "Multiplicity of infection.")
        .Text());
link.Reply += (accepted, note) => { /* show the note */ link.Close(); };
link.Closed += reason => { /* done, expired, idle, ... */ };
link.Start();
```

The manifest needs `BLUETOOTH_ADVERTISE` and `BLUETOOTH_CONNECT`, asked for at run time.
`Session.Sender` throws if the text is not a lablink code or it has expired; `session.App` and
`session.Kinds` say which program showed the code and what it accepts.
`link.Log += text => ...` tells each Bluetooth step (connections, handshakes, packets, refusals)
for the app's own log. The desktop is the device that completes the handshake, i.e. proves it
holds the code's key: other Bluetooth devices around the phone (a printer the app uses, a watch,
anyone who saw the advertisement) can't take the link or end it.

## Messages

YAML with inline documentation: what a field means is a comment on its line, or on the lines
directly above it, so the description travels with the value.

```yaml
lablink: 1
kind: recap.metadata
kind_version: 1
sent_by: LabelForge 0.3
# Slide metadata scanned at the microscope.
fields:
  viral_strain: KOS  # Virus strain the culture was infected with.
  moi: 1  # Multiplicity of infection.
  # Age of the organoid when it was fixed,
  # in days.
  organoid_age_days: 79
```

Values are text, numbers, true / false or null. A `kind` belongs to the receiving program
(`recap.metadata`); the receiver lists the kinds it accepts in its QR code.

## Licence

MIT. See [LICENSE](LICENSE).
