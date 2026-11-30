using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace M2DPlus.Core.Tests;

// No assembly/type loading: these tests read PE metadata, including Rhino/GH without their runtimes.
public sealed class ReleaseIlTests
{
    internal static readonly string Repository = FindRepository();
    internal static readonly string[] Outputs =
    [
        "src/M2DPlus.Core/bin/Release/net8.0/M2DPlus.Core.dll",
        "src/M2DPlus.Rhino/bin/Release/net8.0-windows/M2DPlus.Rhino.dll",
        "src/M2DPlus.Rhino/bin/Release/net8.0/M2DPlus.Rhino.dll",
        "src/M2DPlus.Grasshopper/bin/Release/net8.0-windows/M2DPlus.Grasshopper.gha",
        "src/M2DPlus.Grasshopper/bin/Release/net8.0/M2DPlus.Grasshopper.gha"
    ];
    internal static string[] Missing => Outputs.Where(p => !File.Exists(Path.Combine(Repository, p))).ToArray();

    // xUnit v2 cannot dynamically skip a plain Fact. This Fact subclass only supplies the
    // missing-output skip at discovery; it has no Rhino host, licence check, or custom execution.
    public sealed class ReleaseOutputsFactAttribute : FactAttribute
    {
        public ReleaseOutputsFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("M2DPLUS_REQUIRE_RELEASE_IL") != "1" && Missing is { Length: > 0 } missing)
                Skip = "Release IL scan skipped; build M2DPlus.sln -c Release first. Missing: " + string.Join(", ", missing);
        }
    }

    [ReleaseOutputsFact]
    public void ReleaseFiltersCannotOverwriteLiveFinallyBooleans()
    {
        Assert.True(Missing.Length == 0, "Required Release IL inputs missing: " + string.Join(", ", Missing));
        var failures = Outputs.SelectMany(p => FilterFinallyIl.Scan(Path.Combine(Repository, p))
            .Select(f => p + ": " + f)).ToArray();
        Assert.True(failures.Length == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void BaselineSlabGuardIlIsRejected()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures/il/slab-guard-baseline.json"));
        var fixture = JsonSerializer.Deserialize<FilterFinallyIl.Method>(bytes)!;
        using var original = JsonDocument.Parse(bytes);
        Assert.Equal(original.RootElement.GetProperty("MethodIlSha256").GetString(), Convert.ToHexString(SHA256.HashData(fixture.Code)));
        var failure = Assert.Single(FilterFinallyIl.Find(fixture));
        Assert.Contains("SlabOverlapGuard.Check", failure); Assert.Contains("local 15", failure);
    }

    private static string FindRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "M2DPlus.sln"))) return directory.FullName;
        throw new InvalidOperationException("Cannot find repository root for Release IL checks.");
    }
}

internal static class FilterFinallyIl
{
    // The checked-in negative control contains the original method's IL, Boolean local indices,
    // and real EH regions extracted with this reader from 2a9adb8's Release assembly.
    internal sealed record Region(ExceptionRegionKind Kind, int TryOffset, int TryLength, int HandlerOffset, int HandlerLength, int FilterOffset);
    internal sealed record Method(string Name, byte[] Code, int[] Booleans, Region[] Regions);

    internal static IEnumerable<Method> Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(typeHandle);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = metadata.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                if (!body.ExceptionRegions.Any(r => r.Kind == ExceptionRegionKind.Filter)) continue;
                var locals = body.LocalSignature.IsNil ? [] : metadata.GetStandaloneSignature(body.LocalSignature)
                    .DecodeLocalSignature(new BooleanTypes(), (object?)null);
                yield return new(metadata.GetString(type.Name) + "." + metadata.GetString(method.Name), body.GetILBytes()!,
                    locals.Select((boolean, i) => (boolean, i)).Where(p => p.boolean).Select(p => p.i).ToArray(),
                    body.ExceptionRegions.Select(r => new Region(r.Kind, r.TryOffset, r.TryLength, r.HandlerOffset, r.HandlerLength,
                        r.Kind == ExceptionRegionKind.Filter ? r.FilterOffset : -1)).ToArray());
            }
        }
    }

    internal static IEnumerable<string> Scan(string path) => Read(path).SelectMany(Find);
    internal static IEnumerable<string> Find(Method method)
    {
        var instructions = Locals(method.Code);
        foreach (var filter in method.Regions.Where(r => r.Kind == ExceptionRegionKind.Filter))
        {
            var writes = instructions.Where(i => i.Store && i.Offset >= filter.FilterOffset && i.Offset < filter.HandlerOffset && method.Booleans.Contains(i.Local))
                .Select(i => i.Local).ToHashSet();
            foreach (var cleanup in method.Regions.Where(r => r.Kind == ExceptionRegionKind.Finally && r.TryOffset >= filter.TryOffset &&
                r.TryOffset + r.TryLength <= filter.TryOffset + filter.TryLength))
            foreach (var read in instructions.Where(i => !i.Store && writes.Contains(i.Local) && i.Offset >= cleanup.HandlerOffset &&
                i.Offset < cleanup.HandlerOffset + cleanup.HandlerLength))
                yield return $"{method.Name}: filter overwrites Boolean local {read.Local} read during unwind";
        }
    }

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);
    private static List<(int Offset, int Local, bool Store)> Locals(byte[] il)
    {
        var result = new List<(int, int, bool)>();
        for (var offset = 0; offset < il.Length;)
        {
            var start = offset;
            var value = il[offset++];
            var code = Codes[value == 0xfe ? (short)(0xfe00 | il[offset++]) : value];
            var name = code.Name!;
            if (name.StartsWith("ldloc", StringComparison.Ordinal) || name.StartsWith("stloc", StringComparison.Ordinal))
            {
                var local = code.OperandType == OperandType.ShortInlineVar ? il[offset] :
                    code.OperandType == OperandType.InlineVar ? BitConverter.ToUInt16(il, offset) : name[^1] - '0';
                result.Add((start, local, name.StartsWith("st", StringComparison.Ordinal)));
            }
            offset += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => 4
            };
        }
        return result;
    }

    private sealed class BooleanTypes : ISignatureTypeProvider<bool, object?>
    {
        public bool GetPrimitiveType(PrimitiveTypeCode code) => code == PrimitiveTypeCode.Boolean;
        public bool GetArrayType(bool type, ArrayShape shape) => false;
        public bool GetByReferenceType(bool type) => false;
        public bool GetFunctionPointerType(MethodSignature<bool> signature) => false;
        public bool GetGenericInstantiation(bool type, ImmutableArray<bool> arguments) => false;
        public bool GetGenericMethodParameter(object? context, int index) => false;
        public bool GetGenericTypeParameter(object? context, int index) => false;
        public bool GetModifiedType(bool modifier, bool type, bool required) => type;
        public bool GetPinnedType(bool type) => type;
        public bool GetPointerType(bool type) => false;
        public bool GetSZArrayType(bool type) => false;
        public bool GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte kind) => false;
        public bool GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte kind) => false;
        public bool GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte kind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);
    }
}
