# Fuju.Terminal

A terminal control project for [Fuju](https://github.com/eimsound/Fuju).

## Build

Install the .NET 11 SDK and run these commands from the repository root.

```sh
dotnet restore Fuju.Terminal.slnx
dotnet build Fuju.Terminal.slnx -c Release --no-restore
```

The solution builds the library and its MSTest project under `artifacts/`. Both use Fuju packages from nuget.org
at the version of `Fuju.Sdk` in `global.json`. No separate Fuju checkout is required.

## Licence

[Apache License 2.0](https://github.com/eimsound/Fuju.Terminal/blob/main/LICENSE).
See [NOTICE](https://github.com/eimsound/Fuju.Terminal/blob/main/NOTICE).
