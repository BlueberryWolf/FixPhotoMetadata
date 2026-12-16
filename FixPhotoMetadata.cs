using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Elements.Assets;
using Elements.Core;
using FrooxEngine;
using FrooxEngine.CommonAvatar;
using FrooxEngine.FinalIK;
using HarmonyLib;
using Renderite.Shared;
using ResoniteModLoader;

namespace FixPhotoMetadata;

public class FixPhotoMetadata : ResoniteMod
{
    public override string Name => "FixPhotoMetadata";
    public override string Author => "BlueberryWolf";
    public override string Version => "1.1.0";
    public override string Link => "https://github.com/BlueberryWolf/FixPhotoMetadata";

    [AutoRegisterConfigKey]
    public static readonly ModConfigurationKey<bool> InjectOcclusionKey =
        new("InjectOcclusion", "Inject occlusion and head scale into screenshot metadata", () => true);

    private static ModConfiguration? _config;

    private readonly record struct UserCaptureData(float HeadScale, float? HeadDiameter, bool IsInView);

    private readonly record struct UserSnapshot(
        float3 HeadPosition,
        floatQ HeadOrientation,
        float HeadScale,
        float? HeadDiameter,
        bool IsInView);

    private readonly record struct MediaCaptureTransform(
        float3 Position,
        floatQ Rotation,
        DateTime Timestamp);

    private readonly record struct RenderSnapshot(
        float3 CameraPos,
        floatQ CameraRot,
        float CameraFov,
        Dictionary<User, UserSnapshot> Users,
        DateTime Timestamp);

    private static readonly ConditionalWeakTable<World, Queue<MediaCaptureTransform>> PendingMediaCaptures = new();
    private static readonly ConditionalWeakTable<World, List<RenderSnapshot>> RenderSnapshots = new();
    private static readonly ConditionalWeakTable<PhotoMetadata, Dictionary<string, UserCaptureData>> PhotoUserData = new();
    private static readonly ConditionalWeakTable<object, UserCaptureDataBox> RseUserInfoData = new();

    private sealed class UserCaptureDataBox(UserCaptureData value)
    {
        public readonly UserCaptureData Value = value;
    }

    private static PropertyInfo? _rseUserInfosProp;
    private static PropertyInfo? _rseUserProp;
    private static PropertyInfo? _rseUserIdProp;

    public override void OnEngineInit()
    {
        _config = GetConfiguration();
        var harmony = new Harmony("com.github.BlueberryWolf.FixPhotoMetadata");
        harmony.PatchAll(typeof(FixPhotoMetadata).Assembly);
        PatchResoniteScreenshotExtensions(harmony);
    }

    private static void PatchResoniteScreenshotExtensions(Harmony harmony)
    {
        Type? xmpType = FindType("ResoniteScreenshotExtensions.XmpMetadata");
        Type? metaType = FindType("ResoniteScreenshotExtensions.Metadata");
        if (xmpType is null || metaType is null)
            return;

        ConstructorInfo? metaCtor = metaType.GetConstructor([typeof(PhotoMetadata)]);
        MethodInfo? serializeMethod = xmpType.GetMethod(
            "SerializeMetadataUserInfo",
            BindingFlags.NonPublic | BindingFlags.Static);

        if (metaCtor is null || serializeMethod is null)
            return;

        _rseUserInfosProp = metaType.GetProperty("UserInfos");

        MethodInfo? ctorPostfix = typeof(RsePatch).GetMethod(nameof(RsePatch.MetadataCtorPostfix), BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo? serializePostfix = typeof(RsePatch).GetMethod(nameof(RsePatch.SerializeUserInfoPostfix), BindingFlags.NonPublic | BindingFlags.Static);

        harmony.Patch(metaCtor, postfix: new HarmonyMethod(ctorPostfix));
        harmony.Patch(serializeMethod, postfix: new HarmonyMethod(serializePostfix));
        Msg("Patched ResoniteScreenshotExtensions for head scale and occlusion XMP metadata.");
    }

    private static Type? FindType(string fullName)
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? t = asm.GetType(fullName);
            if (t is not null)
                return t;
        }
        return null;
    }

    // TakePhoto never writes the camera transform onto PhotoMetadata
    [HarmonyPatch(typeof(MediaCaptureManager), "TakePhoto", [typeof(Slot), typeof(int2), typeof(bool)])]
    private static class MediaCaptureManagerPatch
    {
        private static void Prefix(
            MediaCaptureManager __instance,
            SyncRef<Camera> ____camera,
            Sync<bool> ____timerActive)
        {
            Camera? camera = ____camera.Target;
            Slot? parent = camera?.Slot.Parent;
            if (camera is null || parent is null)
                return;

            bool isFirstPerson = __instance.IsUnderLocalUser && !__instance.InputInterface.VR_Active && !____timerActive.Value;
            float3 globalPos = isFirstPerson ? __instance.World.LocalUserViewPosition : parent.GlobalPosition;
            floatQ globalRot = isFirstPerson ? __instance.World.LocalUserViewRotation : parent.GlobalRotation;

            Queue<MediaCaptureTransform> queue = PendingMediaCaptures.GetOrCreateValue(__instance.World);
            lock (queue)
            {
                queue.Enqueue(new MediaCaptureTransform(globalPos, globalRot, DateTime.UtcNow));
            }
        }
    }

    // grab user heads when the frame renders instead of after encoding finishes
    [HarmonyPatch(typeof(RenderManager), "ComputeRenderUpdate")]
    private static class RenderManagerPatch
    {
        private static void Postfix(RenderManager __instance, List<RenderTask> ____scheduledRenderTasks)
        {
            if (____scheduledRenderTasks.Count == 0)
                return;

            List<RenderTask> tasks;
            lock (____scheduledRenderTasks)
            {
                if (____scheduledRenderTasks.Count == 0)
                    return;
                tasks = new List<RenderTask>(____scheduledRenderTasks);
            }

            World world = __instance.World;
            DateTime now = DateTime.UtcNow;
            List<RenderSnapshot> snapshots = RenderSnapshots.GetOrCreateValue(world);

            for (int i = 0; i < tasks.Count; i++)
            {
                RenderTask task = tasks[i];
                float3 camPos = task.root is not null ? task.root.LocalPointToGlobal(in task.position) : task.position;
                floatQ camRot = task.root is not null ? task.root.LocalRotationToGlobal(in task.rotation) : task.rotation;
                float fov = task.parameters.fov;
                bool is360 = fov >= 180f;
                float aspect = task.parameters.resolution.y > 0
                    ? (float)task.parameters.resolution.x / task.parameters.resolution.y
                    : 16f / 9f;

                Dictionary<User, UserSnapshot> users = SnapshotUsers(
                    world,
                    camPos,
                    camRot,
                    fov,
                    is360,
                    aspect,
                    task.excludeObjects,
                    photoSlot: null);

                lock (snapshots)
                {
                    PruneExpired(snapshots, now);
                    snapshots.Add(new RenderSnapshot(camPos, camRot, fov, users, now));
                }
            }
        }
    }

    // needs to run before RSE's RunExport postfix reads PhotoMetadata
    [HarmonyPatch(typeof(PhotoMetadata), "RunExport")]
    private static class PhotoMetadataPatch
    {
        private static void Prefix(PhotoMetadata __instance)
        {
            if (__instance.CameraModel.Value == nameof(MediaCaptureManager))
            {
                MediaCaptureTransform? mediaTransform = DequeueFreshMediaTransform(__instance.World);
                if (mediaTransform.HasValue)
                {
                    __instance.TakenGlobalPosition.Value = mediaTransform.Value.Position;
                    __instance.TakenGlobalRotation.Value = mediaTransform.Value.Rotation;
                }
            }

            RenderSnapshot? snapshot = TakeMatchingSnapshot(
                __instance.World,
                __instance.TakenGlobalPosition.Value,
                __instance.TakenGlobalRotation.Value);

            if (snapshot.HasValue)
            {
                RenderSnapshot snap = snapshot.Value;
                __instance.CameraFOV.Value = snap.CameraFov;

                var data = new Dictionary<string, UserCaptureData>(__instance.UserInfos.Count);
                for (int i = 0; i < __instance.UserInfos.Count; i++)
                {
                    AssetMetadata.UserInfo info = __instance.UserInfos[i];
                    User? user = info.User.Target;
                    string? userId = user?.UserID ?? info.User.LinkedCloudId;

                    if (user is not null && snap.Users.TryGetValue(user, out UserSnapshot u))
                    {
                        info.HeadPosition.Value = u.HeadPosition;
                        info.HeadOrientation.Value = u.HeadOrientation;
                        if (!string.IsNullOrEmpty(userId))
                            data[userId] = new UserCaptureData(u.HeadScale, u.HeadDiameter, u.IsInView);
                    }
                    else if (!string.IsNullOrEmpty(userId))
                    {
                        float userScale = user?.Root is UserRoot r ? MathF.Max(0.001f, r.GlobalScale) : 1f;
                        data[userId] = new UserCaptureData(userScale, MeasureHeadDiameter(user?.Root, userScale), false);
                    }
                }

                PhotoUserData.AddOrUpdate(__instance, data);
                WriteTags(__instance.Slot, data);
                return;
            }

            if (PhotoUserData.TryGetValue(__instance, out _))
                return;

            if (TryReadSavedTags(__instance.Slot, out Dictionary<string, UserCaptureData>? saved))
            {
                PhotoUserData.AddOrUpdate(__instance, saved);
                return;
            }

            Dictionary<string, UserCaptureData> fallbackData = ComputeUserDataFromPhoto(__instance);
            PhotoUserData.AddOrUpdate(__instance, fallbackData);
            WriteTags(__instance.Slot, fallbackData);
        }
    }

    private static MediaCaptureTransform? DequeueFreshMediaTransform(World world)
    {
        if (!PendingMediaCaptures.TryGetValue(world, out Queue<MediaCaptureTransform>? queue))
            return null;

        DateTime cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(30);
        lock (queue)
        {
            while (queue.Count > 0)
            {
                MediaCaptureTransform item = queue.Dequeue();
                if (item.Timestamp >= cutoff)
                    return item;
            }
        }

        return null;
    }

    private static void PruneExpired(List<RenderSnapshot> snapshots, DateTime now)
    {
        DateTime cutoff = now - TimeSpan.FromSeconds(30);
        for (int i = snapshots.Count - 1; i >= 0; i--)
        {
            if (snapshots[i].Timestamp < cutoff)
                snapshots.RemoveAt(i);
        }
    }

    // match by camera transform since overlapping encodes can finish out of order
    private static RenderSnapshot? TakeMatchingSnapshot(World world, float3 camPos, floatQ camRot)
    {
        if (!RenderSnapshots.TryGetValue(world, out List<RenderSnapshot>? snapshots))
            return null;

        floatQ normRot = camRot.Normalized;
        DateTime now = DateTime.UtcNow;

        lock (snapshots)
        {
            PruneExpired(snapshots, now);

            int bestIdx = -1;
            float bestDist = float.MaxValue;

            for (int i = 0; i < snapshots.Count; i++)
            {
                RenderSnapshot snap = snapshots[i];
                floatQ snapRot = snap.CameraRot.Normalized;
                float rotDot = MathF.Abs(normRot.x * snapRot.x + normRot.y * snapRot.y + normRot.z * snapRot.z + normRot.w * snapRot.w);
                if (rotDot < 0.999f)
                    continue;

                float dist = MathX.Distance(camPos, snap.CameraPos);
                if (dist <= 0.15f && dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
                return null;

            RenderSnapshot matched = snapshots[bestIdx];
            snapshots.RemoveAt(bestIdx);
            return matched;
        }
    }

    private static float GetPhotoAspect(PhotoMetadata photo)
    {
        StaticTexture2D? tex = photo.Slot.GetComponent<StaticTexture2D>();
        if (tex?.Asset is { Size: { x: > 0, y: > 0 } size })
            return (float)size.x / size.y;

        return 16f / 9f;
    }

    private static Dictionary<User, UserSnapshot> SnapshotUsers(
        World world,
        float3 camPos,
        floatQ camRot,
        float fov,
        bool is360,
        float aspect,
        List<Slot>? excludeSlots,
        Slot? photoSlot)
    {
        var result = new Dictionary<User, UserSnapshot>();

        floatQ camRotInv = camRot.Normalized.Inverted;
        bool panoramic = is360 || fov >= 180f;
        float tanHalfFov = panoramic ? 0f : MathF.Tan(fov * 0.5f * (MathF.PI / 180f));

        UserRoot? localRoot = world.LocalUser?.Root;
        bool skipLocalAvatar = localRoot is not null &&
            MathX.Distance(camPos, localRoot.HeadPosition) < 0.35f * localRoot.GlobalScale;

        foreach (User user in world.AllUsers)
        {
            if (user.MediaMetadataOptOut || user.HideInScreenshots || user.Root is not UserRoot targetRoot)
                continue;

            float userScale = MathF.Max(0.001f, targetRoot.GlobalScale);
            float? headDiameter = MeasureHeadDiameter(targetRoot, userScale);
            float headRadius = headDiameter.HasValue ? headDiameter.Value * 0.5f : 0.125f * userScale;
            float3 headPos = targetRoot.HeadPosition;
            floatQ headRot = targetRoot.HeadRotation;

            bool visible = IsHeadVisible(
                world,
                camPos,
                camRotInv,
                aspect,
                panoramic,
                tanHalfFov,
                headPos,
                userScale,
                headRadius,
                targetRoot,
                localRoot,
                skipLocalAvatar,
                excludeSlots,
                photoSlot);

            result[user] = new UserSnapshot(headPos, headRot, userScale, headDiameter, visible);
        }

        return result;
    }

    private static Dictionary<string, UserCaptureData> ComputeUserDataFromPhoto(PhotoMetadata photo)
    {
        var result = new Dictionary<string, UserCaptureData>(photo.UserInfos.Count);

        float3 camPos = photo.TakenGlobalPosition.Value;
        floatQ camRotInv = photo.TakenGlobalRotation.Value.Normalized.Inverted;
        float fov = photo.CameraFOV.Value;
        bool is360 = photo.Is360.Value || fov >= 180f;
        float tanHalfFov = is360 ? 0f : MathF.Tan(fov * 0.5f * (MathF.PI / 180f));
        float aspect = GetPhotoAspect(photo);

        UserRoot? localRoot = photo.World.LocalUser?.Root;
        bool skipLocalAvatar = localRoot is not null && MathX.Distance(camPos, localRoot.HeadPosition) < 0.35f * localRoot.GlobalScale;

        for (int i = 0; i < photo.UserInfos.Count; i++)
        {
            AssetMetadata.UserInfo info = photo.UserInfos[i];
            User? user = info.User.Target;
            string? userId = user?.UserID ?? info.User.LinkedCloudId;
            if (string.IsNullOrEmpty(userId))
                continue;

            UserRoot? targetRoot = user?.Root;
            float userScale = targetRoot is not null ? MathF.Max(0.001f, targetRoot.GlobalScale) : 1f;
            float? headDiameter = MeasureHeadDiameter(targetRoot, userScale);
            float headRadius = headDiameter.HasValue ? headDiameter.Value * 0.5f : 0.125f * userScale;
            float3 headPos = info.HeadPosition.Value;

            bool visible = IsHeadVisible(
                photo.World,
                camPos,
                camRotInv,
                aspect,
                is360,
                tanHalfFov,
                headPos,
                userScale,
                headRadius,
                targetRoot,
                localRoot,
                skipLocalAvatar,
                excludeSlots: null,
                photo.Slot);

            result[userId] = new UserCaptureData(userScale, headDiameter, visible);
        }

        return result;
    }

    private static float? MeasureHeadDiameter(UserRoot? targetRoot, float userScale)
    {
        if (targetRoot is null)
            return null;

        AvatarObjectSlot? rootObjectSlot = targetRoot.GetRegisteredComponent<AvatarObjectSlot>(
            s => s.Node.Value == BodyNode.Root && s.Equipped.Target is not null);
        Slot? avatarRoot = rootObjectSlot?.Equipped.Target?.Slot;

        VRIKAvatar? vrik = targetRoot.GetRegisteredComponent<VRIKAvatar>(a => a.IsEquipped);
        avatarRoot ??= vrik?.Slot;

        Slot? headBone = vrik?.IK.Target?.Solver?.BoneReferences?.head?.Target
            ?? avatarRoot?.GetComponentInChildren<BipedRig>(excludeDisabled: true)?.TryGetBone(BodyNode.Head);

        if (headBone is not null && avatarRoot is not null)
        {
            BoundingBox headLocalBounds = BoundingBox.Empty();
            List<SkinnedMeshRenderer> skinned = avatarRoot.GetComponentsInChildren<SkinnedMeshRenderer>(excludeDisabled: true);
            for (int i = 0; i < skinned.Count; i++)
            {
                SkinnedMeshRenderer smr = skinned[i];
                IReadOnlyList<BoneMetadata>? metadata = smr.Mesh.Asset?.BoneMetadata;
                if (metadata is null)
                    continue;

                int count = Math.Min(smr.Bones.Count, metadata.Count);
                for (int b = 0; b < count; b++)
                {
                    if (smr.TryGetBone(b) != headBone)
                        continue;

                    BoneMetadata bm = metadata[b];
                    if (bm.TotalVertexCount > 0 && bm.bounds.IsValid)
                        headLocalBounds.Encapsulate(bm.bounds);
                }
            }

            if (TryGetDiameter(headBone, headLocalBounds, userScale, out float diameter))
                return diameter;
        }

        Slot? fallbackHeadSlot = headBone;
        if (fallbackHeadSlot is null)
        {
            AvatarObjectSlot? headObjectSlot = targetRoot.GetRegisteredComponent<AvatarObjectSlot>(
                s => s.Node.Value == BodyNode.Head && s.Equipped.Target is not null);
            fallbackHeadSlot = headObjectSlot?.Equipped.Target?.Slot;
        }

        if (fallbackHeadSlot is not null)
        {
            BoundingBox headLocalBounds = BoundingBox.Empty();
            List<MeshRenderer> meshes = fallbackHeadSlot.GetComponentsInChildren<MeshRenderer>(
                r => r is not SkinnedMeshRenderer,
                excludeDisabled: true,
                slotFilter: s => s.GetComponent<AvatarNameTagAssigner>() is null && s.GetComponent<AvatarBadgeManager>() is null);

            for (int i = 0; i < meshes.Count; i++)
            {
                MeshRenderer mr = meshes[i];
                if (!mr.IsBoundingBoxAvailable)
                    continue;

                BoundingBox box = mr.LocalBoundingBox;
                if (!box.IsValid)
                    continue;

                if (mr.Slot != fallbackHeadSlot)
                    box = box.Transform(mr.Slot.GetLocalToSpaceMatrix(fallbackHeadSlot));

                headLocalBounds.Encapsulate(box);
            }

            if (TryGetDiameter(fallbackHeadSlot, headLocalBounds, userScale, out float diameter))
                return diameter;
        }

        return null;
    }

    private static bool TryGetDiameter(Slot space, BoundingBox localBounds, float userScale, out float diameter)
    {
        diameter = 0f;
        if (!localBounds.IsValid)
            return false;

        float3 size = localBounds.Size;
        float sx = space.LocalVectorToGlobal(new float3(size.x, 0f, 0f)).Magnitude;
        float sy = space.LocalVectorToGlobal(new float3(0f, size.y, 0f)).Magnitude;
        float sz = space.LocalVectorToGlobal(new float3(0f, 0f, size.z)).Magnitude;

        // median ignores single-axis outliers, 0.8 trims extra bone-bound padding
        float median = MathF.Max(MathF.Min(sx, sy), MathF.Min(MathF.Max(sx, sy), sz));
        if (median <= 0f || float.IsNaN(median) || float.IsInfinity(median))
            return false;

        diameter = Math.Clamp(median * 0.8f, 0.15f * userScale, 0.75f * userScale);
        return true;
    }

    private static bool IsHeadVisible(
        World world,
        float3 camPos,
        floatQ camRotInv,
        float aspect,
        bool is360,
        float tanHalfFov,
        float3 headPos,
        float userScale,
        float headRadius,
        UserRoot? targetRoot,
        UserRoot? localRoot,
        bool skipLocalAvatar,
        List<Slot>? excludeSlots,
        Slot? photoSlot)
    {
        float3 relative = headPos - camPos;
        float dist = relative.Magnitude;

        if (!is360)
        {
            float3 local = camRotInv * relative;
            if (local.z <= 0.05f)
                return false;

            float halfH = local.z * tanHalfFov;
            float halfW = halfH * aspect;

            if (MathF.Abs(local.x) > halfW + headRadius || MathF.Abs(local.y) > halfH + headRadius)
                return false;
        }

        if (dist <= 0.15f * userScale)
            return true;

        bool Filter(ICollider c)
        {
            ColliderType type = c.ColliderType;
            if (type is ColliderType.NoCollision
                or ColliderType.Trigger
                or ColliderType.StaticTrigger
                or ColliderType.StaticTriggerAuto
                or ColliderType.HapticTrigger
                or ColliderType.HapticStaticTriggerAuto)
                return false;

            if (c is Collider col && col.IgnoreRaycasts.Value)
                return false;

            Slot slot = c.Slot;
            if (targetRoot is not null && slot.IsChildOf(targetRoot.Slot, includeSelf: true))
                return false;

            if (skipLocalAvatar && localRoot is not null && slot.IsChildOf(localRoot.Slot, includeSelf: true))
                return false;

            if (excludeSlots is not null)
            {
                for (int i = 0; i < excludeSlots.Count; i++)
                {
                    Slot? excluded = excludeSlots[i];
                    if (excluded is not null && slot.IsChildOf(excluded, includeSelf: true))
                        return false;
                }
            }

            if (photoSlot is not null && slot.IsChildOf(photoSlot, includeSelf: true))
                return false;

            return true;
        }

        if (!IsRayBlocked(world.Physics, camPos, headPos, userScale, Filter))
            return true;

        // retry slightly above eye level so thin props don't hide someone
        float3 upperHead = headPos + float3.Up * (0.08f * userScale);
        return !IsRayBlocked(world.Physics, camPos, upperHead, userScale, Filter);
    }

    private static bool IsRayBlocked(
        PhysicsManager physics,
        float3 origin,
        float3 target,
        float targetScale,
        Predicate<ICollider> filter)
    {
        float3 delta = target - origin;
        float dist = delta.Magnitude;
        float rayDist = dist - MathF.Min(0.08f * targetScale, dist * 0.25f);
        if (rayDist <= 0.01f)
            return false;

        return physics.RaycastOne(origin, delta / dist, rayDist, filter).HasValue;
    }

    private static void WriteTags(Slot photoSlot, Dictionary<string, UserCaptureData> data)
    {
        Slot tagsSlot = photoSlot.FindChild("PhotoMetadata_Tags") ?? photoSlot.AddSlot("PhotoMetadata_Tags", true);
        tagsSlot.PersistentSelf = true;

        DynamicVariableSpace space = tagsSlot.GetComponent<DynamicVariableSpace>()
            ?? tagsSlot.AttachComponent<DynamicVariableSpace>();
        space.SpaceName.Value = "PhotoMetadata";

        foreach ((string userId, UserCaptureData entry) in data)
        {
            Slot userSlot = tagsSlot.FindChild(userId) ?? tagsSlot.AddSlot(userId, true);
            userSlot.PersistentSelf = true;

            SetDynamicVar(userSlot, $"PhotoMetadata/{userId}/headScale", entry.HeadScale);
            if (entry.HeadDiameter.HasValue)
                SetDynamicVar(userSlot, $"PhotoMetadata/{userId}/headDiameter", entry.HeadDiameter.Value);
            SetDynamicVar(userSlot, $"PhotoMetadata/{userId}/isInView", entry.IsInView);
        }
    }

    private static void SetDynamicVar<T>(Slot slot, string name, T value)
    {
        DynamicValueVariable<T> variable = slot.GetComponent<DynamicValueVariable<T>>(v => v.VariableName.Value == name)
            ?? slot.AttachComponent<DynamicValueVariable<T>>();
        variable.VariableName.Value = name;
        variable.Value.Value = value;
    }

    private static bool TryReadSavedTags(Slot photoSlot, out Dictionary<string, UserCaptureData> data)
    {
        data = null!;
        Slot? tagsSlot = photoSlot.FindChild("PhotoMetadata_Tags");
        if (tagsSlot is null || tagsSlot.ChildrenCount == 0)
            return false;

        var map = new Dictionary<string, UserCaptureData>(tagsSlot.ChildrenCount);
        foreach (Slot userSlot in tagsSlot.Children)
        {
            string userId = userSlot.Name;
            DynamicValueVariable<float>? scaleVar = userSlot.GetComponent<DynamicValueVariable<float>>(
                v => v.VariableName.Value is string n && n.EndsWith("/headScale", StringComparison.Ordinal));
            DynamicValueVariable<float>? diameterVar = userSlot.GetComponent<DynamicValueVariable<float>>(
                v => v.VariableName.Value is string n && n.EndsWith("/headDiameter", StringComparison.Ordinal));
            DynamicValueVariable<bool>? viewVar = userSlot.GetComponent<DynamicValueVariable<bool>>();
            if (scaleVar is null && diameterVar is null && viewVar is null)
                continue;

            map[userId] = new UserCaptureData(scaleVar?.Value.Value ?? 1f, diameterVar?.Value.Value, viewVar?.Value.Value ?? true);
        }

        if (map.Count == 0)
            return false;

        data = map;
        return true;
    }

    private static class RsePatch
    {
        internal static void MetadataCtorPostfix(object __instance, PhotoMetadata photoMetadata)
        {
            if (_rseUserInfosProp is null)
                return;

            if (!PhotoUserData.TryGetValue(photoMetadata, out Dictionary<string, UserCaptureData>? map))
                return;

            if (_rseUserInfosProp.GetValue(__instance) is not IEnumerable userInfos)
                return;

            foreach (object? rseUserInfo in userInfos)
            {
                if (rseUserInfo is null)
                    continue;

                _rseUserProp ??= rseUserInfo.GetType().GetProperty("User");
                object? rseUser = _rseUserProp?.GetValue(rseUserInfo);
                if (rseUser is null)
                    continue;

                _rseUserIdProp ??= rseUser.GetType().GetProperty("Id");
                if (_rseUserIdProp?.GetValue(rseUser) is string userId && map.TryGetValue(userId, out UserCaptureData data))
                    RseUserInfoData.AddOrUpdate(rseUserInfo, new UserCaptureDataBox(data));
            }
        }

        internal static void SerializeUserInfoPostfix(XElement element, object userInfo)
        {
            if (!(_config?.GetValue(InjectOcclusionKey) ?? true))
                return;

            if (!RseUserInfoData.TryGetValue(userInfo, out UserCaptureDataBox? box))
                return;

            XNamespace ns = XNamespace.Get("http://ns.baru.dev/resonite-ss-ext/2.0/");
            element.SetAttributeValue(ns + "UI-HeadScale", box.Value.HeadScale.ToString(CultureInfo.InvariantCulture));
            if (box.Value.HeadDiameter.HasValue)
                element.SetAttributeValue(ns + "UI-HeadDiameter", box.Value.HeadDiameter.Value.ToString(CultureInfo.InvariantCulture));
            element.SetAttributeValue(ns + "UI-IsInView", box.Value.IsInView ? "true" : "false");
        }
    }
}
