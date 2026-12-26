# Working on Fuju.Terminal

Fuju.Terminal is a terminal control for [Fuju](https://github.com/eimsound/Fuju). Fuju's
[working rules](https://github.com/eimsound/Fuju/blob/main/AGENTS.md) apply where this file says nothing.
See also [Contributing to Fuju](https://github.com/eimsound/Fuju/blob/main/docs/contributing.md).

## Building the library

- Use only Fuju's public API and published NuGet packages. Set their version once, under `Fuju.Sdk` in
  `global.json`. Changes to Fuju belong upstream.
- Keep the library in `src/Fuju.Terminal` under the file-scoped namespace `Fuju.Terminal`. Only this project
  produces a package. Keep types internal unless part of the public API and document public members in XML.
- Keep the library safe for trimming and Native AOT. Avoid reflection. Treat warnings as errors.
- Keep build output under `artifacts/` and native build products under `native/out/`. Keep one-off checks,
  captures and machine-specific settings outside the repository.

## Verifying a change

Build incrementally. Run the affected tests in `tests/Fuju.Terminal.Tests` once, filtered to the change.
Keep one regression test per mechanism and exercise the component's behaviour through its public API where possible.
Reserve full suites and Native AOT publishes for milestones or checks that need the published form.

## Writing

Write code, comments, documentation and commit messages in English. Describe current behaviour. Keep commits small
and logical, with a one-line imperative message starting with a capital letter and ending without a full stop.
