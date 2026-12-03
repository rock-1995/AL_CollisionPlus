# AL Collision Plus

Native breast collision for AmanatsuLocation. Requires BepInEx 6 IL2CPP.
BepInEx Configuration Manager is optional and provides the F1 settings menu.

For the optional settings menu, install the **IL2CPP build** of [BepInEx Configuration Manager](https://github.com/BepInEx/BepInEx.ConfigurationManager/releases)
and the AL IMGUI patcher from [AL BepisPlugins r21.1.4.1](https://github.com/IllusionMods/BepisPlugins/releases/tag/r21.1.4.1).
Place `AL_IMGUIModule.Il2Cpp.CoreCLR.Patcher.dll` in `BepInEx/patchers/`.

1. Close the game and extract the [release ZIP](https://github.com/rock-1995/AL_CollisionPlus/releases/latest) into the game folder.
2. Restart and use BepInEx Configuration Manager to toggle abdomen, body, ground, or hair contact.

For pregnancy-aware abdomen collision, use AL Pregnancy 0.3.5 or later. Both plugins
retain their own settings. See the [configuration reference](docs/CONFIGURATION.md),
[changelog](CHANGELOG.md), and [build instructions](docs/DEVELOPMENT.md).
