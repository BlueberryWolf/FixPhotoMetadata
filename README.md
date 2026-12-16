# FixPhotoMetadata

A [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader) mod that fixes photo metadata coordinates and timing, and adds head size and visibility data for tools like [GalleVR](https://gallevr.app).

Desktop quick photos and VR finger photos (`MediaCaptureManager`) never write the camera transform onto `PhotoMetadata`, so they end up tagged at your user root. Resonite also waits until image encoding finishes before recording everyone's `HeadPosition`, which shifts player positions whenever anyone is moving. This mod grabs the camera transform and snapshots user heads right when the frame renders, then writes them onto `PhotoMetadata` before export.

If `ResoniteScreenshotExtensions` is installed, it also adds `UI-HeadScale`, `UI-HeadDiameter` (measured from the avatar's head bounds in meters), and `UI-IsInView` (frustum + raycast occlusion check) as separate XMP attributes, plus matching dynamic variables under `PhotoMetadata/<userId>/...` on a `PhotoMetadata_Tags` slot on the photo. You can toggle XMP injection off with `InjectOcclusion` in mod settings.

## Install

Install [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader), drop `FixPhotoMetadata.dll` into `rml_mods`, and launch Resonite.

## Build

```bash
dotnet build -c Release
```

If Resonite isn't in the default Steam path, pass `-p:ResonitePath="D:\SteamLibrary\steamapps\common\Resonite"` (and `-p:CopyToMods=false` to skip copying to `rml_mods`).
