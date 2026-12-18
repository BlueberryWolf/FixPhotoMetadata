# FixPhotoMetadata

A [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader) mod that fixes photo metadata coordinates and timing, and adds head size and visibility data for tools like [GalleVR](https://gallevr.app).

When taking photos on Desktop, quick photos/VR finger photos (via `MediaCaptureManager`) never write the camera transform onto `PhotoMetadata`, so they get tagged at your user root. Resonite also waits until image encoding finishes before recording everyone's `HeadPosition`, which skews player positions if someone is moving while a photo is being taken. This mod grabs/stores the camera transform, and user heads just before the frame is rendered, then writes them onto `PhotoMetadata` before the photo is exported.

Bonus! If [ResoniteScreenshotExtensions](https://github.com/hantabaru1014/ResoniteScreenshotExtensions) is installed, FixPhotoMetadata also adds `UI-HeadScale`, `UI-HeadDiameter`, and `UI-IsInView` as separate XMP attributes, and also adds those as dynamic variables under `PhotoMetadata/<userId>...` on a `PhotoMetadata_Tags` slot on the photo. If you want, you can toggle XMP injection off with `InjectOcclusion` in the mod settings.

## Install

Install [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader), and then drop `FixPhotoMetadata.dll` into `rml_mods`, and launch Resonite.

## Build

```bash
dotnet build -c Release
```

If Resonite isn't in the default Steam path, you can use the argument `-p:ResonitePath="D:\SteamLibrary\steamapps\common\Resonite"` (and `-p:CopyToMods=false` to skip copying to `rml_mods`).
