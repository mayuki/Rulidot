using System.Text.Json.Serialization;
using Rulidot.Containers.Images;

namespace Rulidot.Containers.Store;

/// <summary>
/// The JSON of the store's own files: the images (<c>images.json</c>), the containers (<c>container.json</c>,
/// <c>names.json</c>), the networks and the volumes. They are in one context because a start reads or writes most of
/// them, in both of its processes, and the contract of each type costs every process that uses it a lookup of the
/// type's attributes and the making of its converter, by reflection: tens of microseconds a type under Native AOT. One
/// context makes the types the files share (strings, lists, dictionaries, times) once. The files' properties are
/// named, and none is an enumeration but the containers', so these options write them as their own contexts did.
/// Only the metadata is generated: the generated writers (the fast path) would add a converter to each type's
/// contract, which a start pays for, and do not make writing files this small any faster.
/// </summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true,
    UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ImageIndexFile))]
[JsonSerializable(typeof(ContainerRecord))]
[JsonSerializable(typeof(ContainerNamesFile))]
[JsonSerializable(typeof(NetworkFile))]
[JsonSerializable(typeof(VolumeRecord))]
internal sealed partial class StoreJson : JsonSerializerContext;
