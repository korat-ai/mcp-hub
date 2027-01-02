using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

const string EfRelational = "Microsoft.EntityFrameworkCore.Relational";
const string EfCore = "Microsoft.EntityFrameworkCore";
const string MigrationNamespace = "Microsoft.EntityFrameworkCore.Migrations";
const string ContextNamespace = "Microsoft.EntityFrameworkCore.Infrastructure";
const string PersistenceAssembly = "Korat.Persistence";
const string ContextType = "Korat.Persistence.KoratDbContext";
const string SqlPrefix = "Korat.Cloud.Clustering.Sql.";

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: dotnet run --project tests/release/PackagedSchema -- <assembly-directory> <source-root>");
    return 2;
}

try
{
    using var persistence = new PEReader(File.OpenRead(Path.Combine(args[0], "Korat.Persistence.dll")));
    using var cloud = new PEReader(File.OpenRead(Path.Combine(args[0], "Korat.Cloud.dll")));

    var migrationsPath = Path.Combine(args[1], "src", "Korat.Persistence", "Migrations");
    var expectedMigrations = Directory.EnumerateFiles(migrationsPath)
        .Where(path => path.EndsWith(".cs", StringComparison.Ordinal)
            && !path.EndsWith(".Designer.cs", StringComparison.Ordinal))
        .Select(path => Path.GetFileNameWithoutExtension(path))
        .Where(name => Regex.IsMatch(name, @"\A[0-9]{14}_.+\z"))
        .Order(StringComparer.Ordinal)
        .ToArray();
    var actualMigrations = ReadMigrations(persistence);
    if (!expectedMigrations.SequenceEqual(actualMigrations, StringComparer.Ordinal))
        throw new InvalidDataException(
            $"EF migration list mismatch. Missing: {Describe(expectedMigrations.Except(actualMigrations, StringComparer.Ordinal))}. " +
            $"Unexpected: {Describe(actualMigrations.Except(expectedMigrations, StringComparer.Ordinal))}.");
    CheckDesigners(migrationsPath, expectedMigrations);

    var expectedSql = Directory.EnumerateFiles(Path.Combine(args[1], "apps", "Korat.Cloud", "Clustering", "Sql"))
        .Where(path => path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        .ToDictionary(path => SqlPrefix + Path.GetFileName(path), File.ReadAllBytes, StringComparer.Ordinal);
    var actualSql = ReadResources(cloud);
    var missingSql = expectedSql.Keys.Except(actualSql.Keys, StringComparer.Ordinal).ToArray();
    var unexpectedSql = actualSql.Keys.Except(expectedSql.Keys, StringComparer.Ordinal).ToArray();
    var changedSql = expectedSql.Keys.Intersect(actualSql.Keys, StringComparer.Ordinal)
        .Where(name => !expectedSql[name].AsSpan().SequenceEqual(actualSql[name]))
        .ToArray();

    if (missingSql.Length != 0 || unexpectedSql.Length != 0 || changedSql.Length != 0)
        throw new InvalidDataException(
            $"Embedded SQL file mismatch. Missing: {Describe(missingSql)}. Unexpected: {Describe(unexpectedSql)}. " +
            $"Changed: {Describe(changedSql)}.");

    CheckMigrationSources(persistence, args[0], migrationsPath);

    Console.WriteLine($"Packaged schema verified: {actualMigrations.Length} EF migrations, {actualSql.Count} embedded SQL files.");
    return 0;
}
catch (InvalidDataException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Unable to verify packaged schema: {exception.Message}");
    return 1;
}

void CheckMigrationSources(PEReader pe, string assemblyDirectory, string migrationsDirectory)
{
    const string migrationPrefix = "/src/Korat.Persistence/Migrations/";
    var sha256 = new Guid("8829d00f-11b8-4213-878b-770e8597ac16");
    var expected = Directory.EnumerateFiles(migrationsDirectory, "*.cs", SearchOption.AllDirectories)
        .ToDictionary(
            path => Path.GetRelativePath(migrationsDirectory, path).Replace('\\', '/'),
            path => SHA256.HashData(File.ReadAllBytes(path)),
            StringComparer.Ordinal);
    var seen = new HashSet<string>(StringComparer.Ordinal);

    var assemblyPath = Path.Combine(assemblyDirectory, "Korat.Persistence.dll");
    var pdbPath = Path.Combine(assemblyDirectory, "Korat.Persistence.pdb");
    try
    {
        // The PE debug directory identifies matching symbols. Only open the
        // packaged sibling, regardless of the build path recorded in metadata.
        var found = pe.TryOpenAssociatedPortablePdb(
            assemblyPath, _ => File.OpenRead(pdbPath), out var provider, out var associatedPath);
        using var symbols = provider;
        if (!found || symbols is null || associatedPath is null)
            throw new InvalidDataException("Missing or mismatched portable Korat.Persistence.pdb.");

        var metadata = symbols.GetMetadataReader();
        foreach (var handle in metadata.Documents)
        {
            var document = metadata.GetDocument(handle);
            var path = "/" + metadata.GetString(document.Name).Replace('\\', '/');
            var index = path.LastIndexOf(migrationPrefix, StringComparison.Ordinal);
            if (index < 0)
                continue;

            var name = path[(index + migrationPrefix.Length)..];
            var filename = Path.GetFileName(name);
            if (!expected.TryGetValue(name, out var expectedHash))
                throw new InvalidDataException($"Migration source mismatch: unexpected {filename} in Korat.Persistence.pdb.");
            if (!seen.Add(name))
                throw new InvalidDataException($"Migration source mismatch: duplicate {filename} in Korat.Persistence.pdb.");
            if (metadata.GetGuid(document.HashAlgorithm) != sha256)
                throw new InvalidDataException($"Migration source mismatch: unsupported checksum algorithm for {filename} in Korat.Persistence.pdb.");
            if (!expectedHash.AsSpan().SequenceEqual(metadata.GetBlobBytes(document.Hash)))
                throw new InvalidDataException($"Migration source mismatch: changed {filename}.");
        }
    }
    catch (Exception exception) when (exception is not InvalidDataException)
    {
        throw new InvalidDataException("Unable to verify portable Korat.Persistence.pdb.", exception);
    }

    var missing = expected.Keys.Except(seen, StringComparer.Ordinal).ToArray();
    if (missing.Length != 0)
        throw new InvalidDataException($"Migration source mismatch. Missing from Korat.Persistence.pdb: {Describe(missing)}.");
}

// EF records IDs on generated partial classes. A matching filename alone
// cannot tell us whether the reviewed declaration changed independently.
void CheckDesigners(string directory, string[] ids)
{
    var designers = Directory.EnumerateFiles(directory, "*.Designer.cs")
        .Select(path => Path.GetFileName(path)[..^".Designer.cs".Length])
        .Order(StringComparer.Ordinal);
    if (!designers.SequenceEqual(ids, StringComparer.Ordinal))
        throw new InvalidDataException("Expected a matching EF designer for each migration.");

    foreach (var id in ids)
    {
        var lines = File.ReadLines(Path.Combine(directory, id + ".Designer.cs"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("[Migration(", StringComparison.Ordinal)
                        || line.StartsWith("[DbContext(", StringComparison.Ordinal));
        if (!lines.SequenceEqual(["[DbContext(typeof(KoratDbContext))]", $"[Migration(\"{id}\")]"]))
            throw new InvalidDataException($"Unexpected EF designer attributes for {id}.");
    }
}

string Describe(IEnumerable<string> names)
{
    var list = string.Join(", ", names.Order(StringComparer.Ordinal));
    return list.Length == 0 ? "(none)" : list;
}

string[] ReadMigrations(PEReader pe)
{
    var metadata = ReadAssembly(pe, PersistenceAssembly);
    var foundContext = metadata.TypeDefinitions.Any(handle =>
    {
        var type = metadata.GetTypeDefinition(handle);
        return metadata.StringComparer.Equals(type.Namespace, PersistenceAssembly)
            && metadata.StringComparer.Equals(type.Name, "KoratDbContext");
    });
    if (!foundContext)
        throw new InvalidDataException("Missing KoratDbContext type definition.");

    var ids = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var handle in metadata.TypeDefinitions)
    {
        var type = metadata.GetTypeDefinition(handle);
        if ((type.Attributes & TypeAttributes.Abstract) != 0 || type.GetGenericParameters().Count != 0)
            continue;

        var migrationAttribute = FindAttribute(metadata, type, EfRelational, MigrationNamespace, "MigrationAttribute");
        if (!IsMigration(metadata, type))
        {
            if (!migrationAttribute.IsNil)
                throw new InvalidDataException("MigrationAttribute on a type that does not inherit EF Migration.");
            continue;
        }

        if (migrationAttribute.IsNil)
            throw new InvalidDataException("Concrete EF Migration has no MigrationAttribute.");

        var contextAttribute = FindAttribute(metadata, type, EfCore, ContextNamespace, "DbContextAttribute");
        if (contextAttribute.IsNil)
            throw new InvalidDataException("Concrete EF Migration has no DbContextAttribute.");
        if (ReadAttributeString(metadata, contextAttribute) != ContextType)
            continue;

        var id = ReadAttributeString(metadata, migrationAttribute);
        if (id.Length == 0 || !ids.Add(id))
            throw new InvalidDataException("Empty or duplicate EF Migration identifier.");
    }

    if (ids.Count == 0)
        throw new InvalidDataException("No concrete EF Migrations found.");
    return ids.ToArray();
}

bool IsMigration(MetadataReader metadata, TypeDefinition type)
{
    var baseType = UnwrapBaseType(metadata, type.BaseType);
    var visited = new HashSet<TypeDefinitionHandle>();
    while (baseType.Kind == HandleKind.TypeDefinition && !baseType.IsNil)
    {
        var handle = (TypeDefinitionHandle)baseType;
        if (!visited.Add(handle))
            throw new InvalidDataException("Cyclic type inheritance metadata.");
        baseType = UnwrapBaseType(metadata, metadata.GetTypeDefinition(handle).BaseType);
    }
    return IsAssemblyType(metadata, baseType, EfRelational, MigrationNamespace, "Migration");
}

EntityHandle UnwrapBaseType(MetadataReader metadata, EntityHandle handle)
{
    if (handle.Kind != HandleKind.TypeSpecification)
        return handle;

    // A constructed generic base is encoded as GENERICINST and the
    // underlying type handle, followed by its type arguments.
    var specification = metadata.GetTypeSpecification((TypeSpecificationHandle)handle);
    var signature = metadata.GetBlobReader(specification.Signature);
    if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance
        || signature.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle)
        throw new InvalidDataException("Unexpected base type specification.");
    return signature.ReadTypeHandle();
}

CustomAttributeHandle FindAttribute(
    MetadataReader metadata,
    TypeDefinition type,
    string assembly,
    string @namespace,
    string name)
{
    CustomAttributeHandle result = default;
    foreach (var handle in type.GetCustomAttributes())
    {
        var constructor = metadata.GetCustomAttribute(handle).Constructor;
        if (constructor.Kind != HandleKind.MemberReference)
            continue;

        var member = metadata.GetMemberReference((MemberReferenceHandle)constructor);
        if (!metadata.StringComparer.Equals(member.Name, ".ctor")
            || !IsAssemblyType(metadata, member.Parent, assembly, @namespace, name))
            continue;

        if (!result.IsNil)
            throw new InvalidDataException("Duplicate EF attribute on a type.");
        result = handle;
    }
    return result;
}

bool IsAssemblyType(MetadataReader metadata, EntityHandle handle, string assembly, string @namespace, string name)
{
    if (handle.IsNil || handle.Kind != HandleKind.TypeReference)
        return false;
    var reference = metadata.GetTypeReference((TypeReferenceHandle)handle);
    if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference
        || !metadata.StringComparer.Equals(reference.Namespace, @namespace)
        || !metadata.StringComparer.Equals(reference.Name, name))
        return false;
    var assemblyReference = metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
    return metadata.StringComparer.Equals(assemblyReference.Name, assembly);
}

string ReadAttributeString(MetadataReader metadata, CustomAttributeHandle handle)
{
    // Both attributes encode one fixed SerString argument (string or System.Type)
    // followed by the empty named-argument list.
    var blob = metadata.GetBlobReader(metadata.GetCustomAttribute(handle).Value);
    if (blob.ReadUInt16() != 1)
        throw new InvalidDataException("Invalid EF attribute prolog.");
    var value = blob.ReadSerializedString();
    if (value is null || blob.ReadUInt16() != 0 || blob.RemainingBytes != 0)
        throw new InvalidDataException("Invalid EF attribute value.");
    return value;
}

Dictionary<string, byte[]> ReadResources(PEReader pe)
{
    var metadata = ReadAssembly(pe, "Korat.Cloud");
    var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
    var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);

    foreach (var handle in metadata.ManifestResources)
    {
        var resource = metadata.GetManifestResource(handle);
        var name = metadata.GetString(resource.Name);
        if (!name.StartsWith(SqlPrefix, StringComparison.Ordinal)
            || !name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            continue;

        if (!resource.Implementation.IsNil)
            throw new InvalidDataException($"SQL resource is not embedded in the assembly: {name}.");
        if (directory.RelativeVirtualAddress == 0 || directory.Size < sizeof(int)
            || resource.Offset < 0 || resource.Offset > directory.Size - sizeof(int))
            throw new InvalidDataException($"SQL resource offset lies outside resource directory: {name}.");

        // The offset is relative to the CLI resource directory. Compare the
        // payload itself, excluding its four-byte length prefix.
        var offset = checked((int)resource.Offset);
        var section = pe.GetSectionData(directory.RelativeVirtualAddress);
        var reader = section.GetReader(offset, directory.Size - offset);
        var length = reader.ReadInt32();
        if (length < 0 || length > reader.RemainingBytes)
            throw new InvalidDataException($"Invalid SQL resource length: {name}.");

        if (!resources.TryAdd(name, reader.ReadBytes(length)))
            throw new InvalidDataException($"Duplicate embedded SQL resource name: {name}.");
    }
    if (resources.Count == 0)
        throw new InvalidDataException("No embedded SQL resources found.");
    return resources;
}

MetadataReader ReadAssembly(PEReader pe, string name)
{
    var metadata = pe.GetMetadataReader();
    if (!metadata.IsAssembly || !metadata.StringComparer.Equals(metadata.GetAssemblyDefinition().Name, name))
        throw new InvalidDataException($"Expected assembly identity '{name}'.");
    return metadata;
}
