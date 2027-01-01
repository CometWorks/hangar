using System.Collections.Generic;
using ProtoBuf;

// The messages between the Hangar mod's screen and the Hangar plugin. The same file is in the plugin
// (ServerPlugin) and in the mod (Mod/Data/Scripts/HangarMod); tests/test_protocol.py checks that they
// are equal. It has to stay in the mod scripts' C# 6.
namespace HangarMod
{
    public static class HangarProtocol
    {
        // A change that an older mod or plugin would misread takes a new version
        public const int Version = 1;

        // The network channel. Other mods may use the same number, so each message starts with a tag.
        public const ushort Channel = 47219;
        public const string RequestTag = "HangarRequest";
        public const string AnswerTag = "HangarAnswer";
    }

    public enum HangarVerb
    {
        List,
        Info,
        Save,
        Load,
        Undo,
        Remove,
    }

    /// <summary>
    /// What the player asks for. It doesn't say who asks: the plugin takes the sender from the network.
    /// </summary>
    [ProtoContract]
    public class HangarRequest
    {
        [ProtoMember(1)]
        public string Tag;

        [ProtoMember(2)]
        public int Version;

        [ProtoMember(3)]
        public int Seq;

        [ProtoMember(4)]
        public HangarVerb Verb;

        /// <summary>The entry's id; for Save a grid name, or empty for the grid the player looks at</summary>
        [ProtoMember(5)]
        public string Text;

        [ProtoMember(6)]
        public bool NearPlayer;
    }

    /// <summary>A request gets one answer or more, all with its Seq. The first one ends the wait.</summary>
    [ProtoContract]
    public class HangarAnswer
    {
        [ProtoMember(1)]
        public string Tag;

        [ProtoMember(2)]
        public int Version;

        [ProtoMember(3)]
        public int Seq;

        /// <summary>The plugin did what was asked. If not, Text says why.</summary>
        [ProtoMember(4)]
        public bool Done;

        [ProtoMember(5)]
        public string Text;

        /// <summary>The answer to List: Rows, Limit and NearChoice are set</summary>
        [ProtoMember(6)]
        public bool Listed;

        [ProtoMember(7)]
        public List<HangarRow> Rows;

        /// <summary>How many grids the player may store, 0 for any number</summary>
        [ProtoMember(8)]
        public int Limit;

        /// <summary>The player may choose to load a grid nearby, and it makes a difference</summary>
        [ProtoMember(9)]
        public bool NearChoice;

        /// <summary>The answer to Info</summary>
        [ProtoMember(10)]
        public HangarDetails Details;
    }

    /// <summary>A stored grid, as !hangar list shows it</summary>
    [ProtoContract]
    public class HangarRow
    {
        [ProtoMember(1)]
        public string Id;

        [ProtoMember(2)]
        public string Name;

        [ProtoMember(3)]
        public int Grids;

        [ProtoMember(4)]
        public int Blocks;

        [ProtoMember(5)]
        public int Pcu;

        [ProtoMember(6)]
        public string Saved;

        [ProtoMember(7)]
        public string Zone;
    }

    /// <summary>What !hangar info adds to the row</summary>
    [ProtoContract]
    public class HangarDetails
    {
        [ProtoMember(1)]
        public string Id;

        [ProtoMember(2)]
        public string Owner;

        [ProtoMember(3)]
        public string Kind;

        [ProtoMember(4)]
        public int Static;

        [ProtoMember(5)]
        public int Large;

        [ProtoMember(6)]
        public int Small;

        [ProtoMember(7)]
        public double X;

        [ProtoMember(8)]
        public double Y;

        [ProtoMember(9)]
        public double Z;
    }
}
