#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace EnCn.LiveTranslator.UnityPlugin
{
    internal static class JsonCodec
    {
        private static readonly DataContractJsonSerializer WireSerializer = CreateSerializer(typeof(WireMessage));

        public static DataContractJsonSerializer CreateSerializer(Type type)
        {
            return new DataContractJsonSerializer(type, new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true,
            });
        }

        public static byte[] Serialize(WireMessage message)
        {
            using (var stream = new MemoryStream())
            {
                WireSerializer.WriteObject(stream, message);
                return stream.ToArray();
            }
        }

        public static WireMessage Deserialize(byte[] payload)
        {
            using (var stream = new MemoryStream(payload))
            {
                return WireSerializer.ReadObject(stream) as WireMessage;
            }
        }
    }

    [DataContract]
    internal sealed class WireMessage
    {
        [DataMember(Name = "type")]
        public string Type { get; set; }

        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "kind")]
        public string Kind { get; set; }

        [DataMember(Name = "text")]
        public string Text { get; set; }

        [DataMember(Name = "translation", EmitDefaultValue = false)]
        public string Translation { get; set; }

        [DataMember(Name = "pid", EmitDefaultValue = false)] public int ProcessId { get; set; }
        [DataMember(Name = "context", EmitDefaultValue = false)] public string Context { get; set; }
        [DataMember(Name = "node_id", EmitDefaultValue = false)] public string NodeId { get; set; }
        [DataMember(Name = "branch_path", EmitDefaultValue = false)] public string BranchPath { get; set; }
        [DataMember(Name = "route_anchor", EmitDefaultValue = false)] public bool RouteAnchor { get; set; }
        [DataMember(Name = "speaker_key", EmitDefaultValue = false)] public string SpeakerKey { get; set; }
        [DataMember(Name = "speaker_display", EmitDefaultValue = false)] public string SpeakerDisplay { get; set; }
        [DataMember(Name = "skipping", EmitDefaultValue = false)] public bool? IsSkipping { get; set; }
        [DataMember(Name = "version", EmitDefaultValue = false)] public int Version { get; set; }
        [DataMember(Name = "anchorId", EmitDefaultValue = false)] public string AnchorId { get; set; }
        [DataMember(Name = "anchorKind", EmitDefaultValue = false)] public string AnchorKind { get; set; }
        [DataMember(Name = "anchorText", EmitDefaultValue = false)] public string AnchorText { get; set; }
        [DataMember(Name = "anchorContext", EmitDefaultValue = false)] public string AnchorContext { get; set; }
        [DataMember(Name = "anchorLocation", EmitDefaultValue = false)] public string AnchorLocation { get; set; }
        [DataMember(Name = "entries", EmitDefaultValue = false)] public List<WireRouteEntry> Entries { get; set; }
        [DataMember(Name = "cursor", EmitDefaultValue = false)] public string Cursor { get; set; }
        [DataMember(Name = "page", EmitDefaultValue = false)] public int Page { get; set; }
        [DataMember(Name = "requestId", EmitDefaultValue = false)] public string RequestId { get; set; }
        [DataMember(Name = "truncated", EmitDefaultValue = false)] public bool Truncated { get; set; }
        [DataMember(Name = "reason", EmitDefaultValue = false)] public string Reason { get; set; }
    }

    [DataContract]
    internal sealed class WireRouteEntry
    {
        [DataMember(Name = "kind")] public string Kind { get; set; }
        [DataMember(Name = "text")] public string Text { get; set; }
        [DataMember(Name = "context")] public string Context { get; set; }
        [DataMember(Name = "node_id")] public string NodeId { get; set; }
        [DataMember(Name = "branch_path")] public string BranchPath { get; set; }
        [DataMember(Name = "speaker_key")] public string SpeakerKey { get; set; }
        [DataMember(Name = "speaker_display")] public string SpeakerDisplay { get; set; }
        [DataMember(Name = "confidence")] public string Confidence { get; set; }
    }

}
