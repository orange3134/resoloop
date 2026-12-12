[English](README.md)｜[日本語](README_JA.md)

# resoloop

![resoloop_logo](./resource/resoloop_resonite_16_9.png)

resoloop is a CLI for controlling Resonite worlds from AI agents such as Codex and Claude Code.

Tell the AI what you want to create, and it will inspect the current world, describe the Slot and Component structure in files, and apply and verify the result through ResoniteLink. Because the work is stored as files, you can apply the same structure repeatedly and track changes with Git.

You can also import existing content without changing the world, then search and analyze it offline to prepare for porting to another platform. Generated content is automatically labeled with the tool name and version.

> [!NOTE]
> Version 0.1.0 is the first stable release. ResoniteLink remains in Beta.

## Installation

Requirements:

- Windows 10 or 11
- [`.NET 11 SDK`](https://dotnet.microsoft.com/download/dotnet/11.0)
- Resonite
- An AI coding agent such as Codex or Claude Code

Install resoloop in PowerShell:

~~~powershell
dotnet tool install --global ResoLoop --version 0.2.0
resoloop --version
~~~

If resoloop is already installed, update it with the following command:

~~~powershell
dotnet tool update --global ResoLoop --version 0.2.0
~~~

## Usage

### 1. Create a project

Create a dedicated project for each thing you want to build in Resonite.

~~~powershell
resoloop init MyResoniteProject
Set-Location MyResoniteProject
~~~

### 2. Configure ResoniteLink

1. Start Resonite and open the world you want to edit.
2. Open the `Settings` tab on the Dashboard's `Session` page.
3. Select `Enable ResoniteLink` in the lower-left corner.
4. Once `ResoniteLink running on port: ...` appears, ResoniteLink is ready.

The AI can then use resoloop to find the port and connect automatically.

You can also set the connection yourself using an environment variable, but this is optional.

For example, if the displayed port is `12449`:

~~~powershell
$env:RESONITE_LINK_URL="ws://localhost:12449"
resoloop doctor
~~~

The setup is complete when `ready` appears at the end.

### 3. Ask the AI to work on your project

Open the project you created in an AI agent. If you have continued using the same AI session since creating the project, reopen the session once so that the agent can discover the generated Skill.

Then describe what you want to build in Resonite using ordinary language. For example:

~~~text
Create a teleporter gun in Resonite. Make it an equippable item shaped like a gun. When fired, it should launch a projectile in an arc and teleport me to the point where the projectile lands.
~~~

## Blender modeling

When you ask for a complex model, resoloop may use Blender.

If Blender is installed on your PC, resoloop detects and uses it automatically.

You do not need to have Blender open.

## Plugins

A plugin adds commands, skills, UIX recipes and tool checks to one ResoLoop project.

Install one with `resoloop plugin install SOURCE`, list the installed plugins with `resoloop plugin list`, and run a plugin command with `resoloop [--project DIR] COMMAND`.

Use `resoloop doctor --project DIR` to check a project's connection settings and plugin tools. If `resoloop help` has no `plugin install` entry, build ResoLoop from source.

For Flux DLL diagnostics and catalog refresh, see [Flux managed data and catalog](README-DETAILS.md#flux-managed-data-and-catalog).

See the [plugin guide](https://github.com/orange3134/resoloop/blob/main/docs/PLUGINS.md) and the [minimal example](https://github.com/orange3134/resoloop/tree/main/examples/plugins/hello).

## Learn more

- [Detailed documentation](README-DETAILS.md) — agent workflows, commands, import and offline analysis, and limitations
- [Quick start](docs/QUICKSTART.md) — detailed steps including applying, verifying, and using ProtoFlux
- [Declaration format](docs/DECLARATIVE.md) — specification for `content/*.json`
- [Roadmap](docs/ROADMAP.md)

## License

[AGPL-3.0-or-later](LICENSE)
