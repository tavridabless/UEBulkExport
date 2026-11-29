using System.Text.Json;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse_Conversion.Animations;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Formats.Meshes;
using CUE4Parse_Conversion.Options;

namespace UEBulkExport;

internal sealed record BlueprintSkeletalBone(string Name, int ParentIndex);
internal sealed record BlueprintExtractedSkeleton(string SourceObjectPath, IReadOnlyList<BlueprintSkeletalBone> Bones);
internal sealed record BlueprintExtractedSkeletalMesh(string SourceObjectPath, string SkeletonPath, string GeometryPath);
internal sealed record BlueprintExtractedAnimation(string SourceObjectPath, string SkeletonPath, string TracksPath);
internal sealed record BlueprintSkeletalExtraction(IReadOnlyList<BlueprintExtractedSkeleton> Skeletons,
    IReadOnlyList<BlueprintExtractedSkeletalMesh> Meshes, IReadOnlyList<BlueprintExtractedAnimation> Animations,
    IReadOnlyList<BlueprintMeshExtractionIssue> Warnings)
{
    public static BlueprintSkeletalExtraction Empty { get; } = new([], [], [], []);
}

internal readonly record struct BlueprintBoneRotation(double X, double Y, double Z, double W);
internal sealed record BlueprintAnimationTrack(string Bone, BlueprintComponentVector[] Translations,
    BlueprintBoneRotation[] Rotations, BlueprintComponentVector[] Scales);
internal sealed record BlueprintAnimationTracks(int SchemaVersion, int FrameCount, int RateNumerator, int RateDenominator,
    float RateScale, IReadOnlyList<BlueprintAnimationTrack> Tracks);

public sealed partial class BulkExporter
{
    private const int MaxSkeletalBones = 1024;
    private const int MaxAnimationSamples = 250_000;
    private static readonly JsonSerializerOptions AnimationJson = new(JsonSerializerDefaults.Web);

    internal Task<BlueprintSkeletalExtraction> ExtractBlueprintSkeletalAsync(IReadOnlyCollection<BlueprintSkeletalSettings> references,
        string outputDirectory, CancellationToken ct) => Task.Run(() => ExtractBlueprintSkeletal(references, outputDirectory, ct), ct);

    private BlueprintSkeletalExtraction ExtractBlueprintSkeletal(IReadOnlyCollection<BlueprintSkeletalSettings> references,
        string outputDirectory, CancellationToken ct)
    {
        var skeletons = new Dictionary<string, (USkeleton Source, BlueprintExtractedSkeleton Result)>(StringComparer.OrdinalIgnoreCase);
        var meshes = new Dictionary<string, BlueprintExtractedSkeletalMesh>(StringComparer.OrdinalIgnoreCase);
        var animations = new List<BlueprintExtractedAnimation>();
        var warnings = new List<BlueprintMeshExtractionIssue>();
        var options = new ExportOptions(meshFormat: EMeshFormat.Gltf2, meshQuality: EMeshQuality.Highest,
            texturePlatform: _options.Platform, exportMaterials: false, exportMorphTargets: false, socketFormat: ESocketFormat.None);

        foreach (var path in references.Select(item => item.Mesh).Where(IsGameAsset).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var mesh = LoadSkeletalAsset<USkeletalMesh>(path, "SkeletalMesh", ct);
                var skeletonPath = BlueprintRecoveryScan.ReadTopLevelAssetPath(mesh.Skeleton, static type => type == "/Script/Engine.Skeleton");
                if (skeletonPath is null)
                    throw new UserFacingException("The skeletal mesh does not identify an exact source Skeleton.");
                if (!skeletons.TryGetValue(skeletonPath, out var skeleton))
                {
                    var source = LoadSkeletalAsset<USkeleton>(skeletonPath, "Skeleton", ct);
                    var bones = ReadSkeletonBones(source.ReferenceSkeleton);
                    skeleton = (source, new BlueprintExtractedSkeleton(skeletonPath, bones));
                    skeletons.Add(skeletonPath, skeleton);
                    if (source.VirtualBones.Length > 0 || source.Sockets.Length > 0 || source.AnimRetargetSources is { Count: > 0 } ||
                        source.BoneTree?.Any(mode => mode.ToString() != "Animation") == true)
                        Warn(skeletonPath, "Skeleton sockets, virtual bones and retarget settings were omitted.");
                }
                ValidateReferenceSkeleton(mesh.ReferenceSkeleton, skeleton.Source.ReferenceSkeleton);

                using var dto = new SkeletalMeshDto(mesh, EMeshQuality.Highest, ENaniteMeshFormat.NoNanite, exportMorphTarget: false);
                if (dto.LODs is not [{ SourceLodIndex: 0, IsNanite: false } lod] ||
                    lod.Vertices.Length == 0 || !lod.Sections.Any(section => section.NumFaces > 0))
                    throw new UserFacingException("The skeletal mesh has no readable conventional LOD0.");
                var file = new GltfMeshFormat().BuildSkeletalMesh(mesh.Name, path, options, dto);
                if (file is not [{ Extension: "glb" } glb] || !IsBinaryGltf(glb.Data))
                    throw new UserFacingException("CUE4Parse did not produce a self-contained skinned GLB.");
                var destination = Path.Combine(outputDirectory, "skin-" + Guid.NewGuid().ToString("N") + ".glb");
                ct.ThrowIfCancellationRequested();
                AtomicFile.WriteAllBytes(destination, glb.Data);
                meshes.Add(path, new BlueprintExtractedSkeletalMesh(path, skeletonPath, destination));
                if (mesh.LODModels is { Length: > 1 } || mesh.PhysicsAsset is { IsNull: false } ||
                    mesh.Sockets.Length > 0 || mesh.MorphTargets.Length > 0 || mesh.Materials.Any(material => material is { IsNull: false }))
                    Warn(path, "Additional skeletal LODs, original material bindings, physics, sockets and morph targets are outside the skeletal mesh recovery subset.");
            }
            catch (Exception error) when (BlueprintRecoveryScan.IsReadFailure(error)) { Warn(path, error.Message); }
        }

        foreach (var group in references.Where(item => item.Playback is { } playback && IsGameAsset(playback.Animation))
                     .GroupBy(item => item.Playback!.Animation, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var path = group.Key;
            try
            {
                var animation = LoadSkeletalAsset<UAnimSequence>(path, "AnimSequence", ct);
                var skeletonPath = animation.Skeleton is { IsNull: false } reference
                    ? BlueprintRecoveryScan.ReadTopLevelAssetPath(reference, static type => type == "/Script/Engine.Skeleton") : null;
                if (skeletonPath is null || !skeletons.TryGetValue(skeletonPath, out var skeleton) ||
                    !group.Any(item => meshes.TryGetValue(item.Mesh, out var mesh) && string.Equals(mesh.SkeletonPath, skeletonPath, StringComparison.OrdinalIgnoreCase)))
                    throw new UserFacingException("The animation does not use the Skeleton of a recovered skeletal mesh.");
                var tracks = BakeBlueprintAnimation(animation, skeleton.Source, ct);
                var destination = Path.Combine(outputDirectory, "tracks-" + Guid.NewGuid().ToString("N") + ".json");
                AtomicFile.WriteAllBytes(destination, JsonSerializer.SerializeToUtf8Bytes(tracks, AnimationJson));
                animations.Add(new BlueprintExtractedAnimation(path, skeletonPath, destination));
                if (animation.CompressedCurveNames is { Length: > 0 } || animation.Properties.Any(tag => tag.Name.Text is
                        "Notifies" or "AuthoredSyncMarkers" or "bEnableRootMotion" or "bForceRootLock"))
                    Warn(path, "Animation curves, notifies, synchronization markers and root-motion settings were omitted.");
            }
            catch (Exception error) when (BlueprintRecoveryScan.IsReadFailure(error)) { Warn(path, error.Message); }
        }

        var usedSkeletons = meshes.Values.Select(mesh => mesh.SkeletonPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new BlueprintSkeletalExtraction(skeletons.Values.Where(item => usedSkeletons.Contains(item.Result.SourceObjectPath))
            .Select(item => item.Result).ToArray(), meshes.Values.ToArray(), animations, warnings);

        static bool IsGameAsset(string path) => path.StartsWith("/Game/", StringComparison.Ordinal);
        void Warn(string path, string message) => warnings.Add(new BlueprintMeshExtractionIssue(path, message));
    }

    private T LoadSkeletalAsset<T>(string path, string className, CancellationToken ct) where T : UObject
    {
        if (!BlueprintRecovery.IsStaticMeshObjectPath(path))
            throw new UserFacingException($"The {className} path is not a supported exact Unreal asset path.");
        var separator = path.IndexOf('.');
        var packagePath = path[..separator];
        var name = path[(separator + 1)..];
        var file = ResolveBlueprintMeshPackage(packagePath);
        if (file is null || !IsWithinBlueprintMeshSourceBudget(file))
            throw new UserFacingException($"The exact {className} package is absent or exceeds the asset byte limit.");
        var package = _provider.LoadPackage(file);
        if (package is IoPackage && !string.Equals(package.Name, packagePath, StringComparison.OrdinalIgnoreCase) ||
            !package.IsFullyLoaded || package.ExportMapLength > MaxBlueprintMeshPackageExports)
            throw new UserFacingException($"The mounted {className} package has an incompatible name or export table.");
        var export = BlueprintRecoveryScan.FindTopLevelAssetExport(package, name, type => type == $"/Script/Engine.{className}", ct);
        return export?.Load<T>() ?? throw new UserFacingException($"The exact {className} export could not be decoded.");
    }

    private static BlueprintSkeletalBone[] ReadSkeletonBones(FReferenceSkeleton skeleton)
    {
        if (skeleton.FinalRefBoneInfo.Length is < 1 or > MaxSkeletalBones ||
            skeleton.FinalRefBoneInfo.Length != skeleton.FinalRefBonePose.Length)
            throw new UserFacingException("The reference skeleton has missing data or too many bones.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bones = new BlueprintSkeletalBone[skeleton.FinalRefBoneInfo.Length];
        for (var index = 0; index < bones.Length; index++)
        {
            var bone = skeleton.FinalRefBoneInfo[index];
            var name = bone.Name.Text;
            if (bone.Name.IsNone || name.Length > 128 || name.Any(char.IsControl) || !names.Add(name) ||
                (index == 0 ? bone.ParentIndex != -1 : bone.ParentIndex < 0 || bone.ParentIndex >= index))
                throw new UserFacingException("The reference skeleton has invalid names or an unsupported bone hierarchy.");
            bones[index] = new BlueprintSkeletalBone(name, bone.ParentIndex);
        }
        return bones;
    }

    private static void ValidateReferenceSkeleton(FReferenceSkeleton left, FReferenceSkeleton right)
    {
        if (!ReadSkeletonBones(left).SequenceEqual(ReadSkeletonBones(right)))
            throw new UserFacingException("The mesh and its Skeleton use different bone names or parent order.");
        for (var index = 0; index < left.FinalRefBonePose.Length; index++)
        {
            var a = left.FinalRefBonePose[index];
            var b = right.FinalRefBonePose[index];
            var bone = left.FinalRefBoneInfo[index].Name.Text;
            if (!SameVector(a.Translation, b.Translation) || !SameVector(a.Scale3D, b.Scale3D))
                throw new UserFacingException($"The mesh's reference translation or scale differs from the Skeleton at {bone}. " +
                    $"Mesh position {a.Translation}, scale {a.Scale3D}; Skeleton position {b.Translation}, scale {b.Scale3D}.");
            var dot = a.Rotation.X * b.Rotation.X + a.Rotation.Y * b.Rotation.Y + a.Rotation.Z * b.Rotation.Z + a.Rotation.W * b.Rotation.W;
            if (!double.IsFinite(dot) || Math.Abs(Math.Abs(dot) - 1) > 0.0001)
                throw new UserFacingException($"The mesh's reference rotation differs from the Skeleton at {bone}.");
        }

        static bool SameVector(FVector a, FVector b) => Math.Abs(a.X - b.X) < 0.0001 &&
            Math.Abs(a.Y - b.Y) < 0.0001 && Math.Abs(a.Z - b.Z) < 0.0001;
    }

    private static BlueprintAnimationTracks BakeBlueprintAnimation(UAnimSequence animation, USkeleton skeleton, CancellationToken ct)
    {
        var bones = ReadSkeletonBones(skeleton.ReferenceSkeleton);
        var indices = animation.GetTrackMap().Select(track => track.BoneTreeIndex).Distinct().ToArray();
        var keyCount = animation.NumFrames;
        if (animation.AdditiveAnimType != EAdditiveAnimationType.AAT_None || animation.Interpolation != EAnimInterpolationType.Linear ||
            !animation.RetargetSource.IsNone || animation.RetargetSourceAssetReferencePose is { Length: > 0 })
            throw new UserFacingException("Only non-additive linear sequences without a separate retarget source are supported.");
        if (!float.IsFinite(animation.SequenceLength) || animation.SequenceLength <= 0 ||
            !float.IsFinite(animation.RateScale) || indices.Length == 0 || indices.Length != animation.GetNumTracks() ||
            indices.Any(index => index < 0 || index >= bones.Length) || keyCount < 2 || (long)keyCount * indices.Length > MaxAnimationSamples)
            throw new UserFacingException("The animation has missing bone tracks, invalid duration or too many decoded samples.");
        var numerator = Math.Round((keyCount - 1) * 1000d / animation.SequenceLength);
        if (numerator is < 1 or > 480_000)
            throw new UserFacingException("The animation sample rate is outside the supported range.");
        var decoded = animation.ConvertAnims();
        if (decoded.Sequences is not [var sequence] || sequence.NumFrames != keyCount || sequence.Tracks.Count != bones.Length)
            throw new UserFacingException("CUE4Parse did not decode a complete sequence bound to the source skeleton.");
        var result = new List<BlueprintAnimationTrack>(indices.Length);
        foreach (var index in indices.Order())
        {
            var source = sequence.Tracks[index];
            if (source.KeyPos.Length == 0 && source.KeyQuat.Length == 0 && source.KeyScale.Length == 0)
                throw new UserFacingException($"CUE4Parse did not decode the bone track {bones[index].Name}.");
            var positions = new BlueprintComponentVector[keyCount];
            var rotations = new BlueprintBoneRotation[keyCount];
            var scales = new BlueprintComponentVector[keyCount];
            var rest = skeleton.ReferenceSkeleton.FinalRefBonePose[index];
            for (var frame = 0; frame < keyCount; frame++)
            {
                ct.ThrowIfCancellationRequested();
                var position = rest.Translation;
                var rotation = rest.Rotation;
                var scale = rest.Scale3D;
                source.GetBoneTransform(frame, keyCount, ref rotation, ref position, ref scale);
                positions[frame] = SampleVector(position);
                scales[frame] = SampleVector(scale);
                var length = Math.Sqrt(rotation.X * rotation.X + rotation.Y * rotation.Y + rotation.Z * rotation.Z + rotation.W * rotation.W);
                if (!double.IsFinite(length) || length < 0.000001)
                    throw new UserFacingException("The decoded animation contains an invalid rotation.");
                rotations[frame] = new BlueprintBoneRotation(rotation.X / length, rotation.Y / length, rotation.Z / length, rotation.W / length);
            }
            result.Add(new BlueprintAnimationTrack(bones[index].Name, positions, rotations, scales));
        }
        return new BlueprintAnimationTracks(1, keyCount - 1, (int)numerator, 1000, animation.RateScale, result);

        static BlueprintComponentVector SampleVector(FVector value) =>
            double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z)
                ? new BlueprintComponentVector(value.X, value.Y, value.Z)
                : throw new UserFacingException("The decoded animation contains a non-finite transform.");
    }
}
