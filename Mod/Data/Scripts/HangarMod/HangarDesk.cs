using System;
using System.Collections.Generic;
using Sandbox.ModAPI;

namespace HangarMod
{
    /// <summary>
    /// What the screen knows and asks for. It decides nothing: the plugin checks every request, and the
    /// screen shows the plugin's own words.
    /// </summary>
    public class HangarDesk
    {
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

        // A save or load goes through the storage, which on a cluster is on another computer
        private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(60);

        // A load is answered, and then there may be a second answer on how to undo it
        private const int MaxActionAnswers = 2;

        // What HangarRow.Id always has
        private const int IdLength = 32;

        // Of the rows in the current list
        private readonly Dictionary<string, HangarDetails> details =
            new Dictionary<string, HangarDetails>();

        // Starts anywhere, so an answer meant for something else doesn't have the number of a request
        private int lastSeq = Guid.NewGuid().GetHashCode() & 0x3FFFFFFF;
        private int pendingSeq;
        private HangarVerb pendingVerb;
        private string pendingText;
        private DateTime deadline;
        private bool listWanted;

        // The last save, load, undo or remove: its answers go to the note, also late ones
        private int actionSeq;
        private int actionAnswers;

        private string infoAskedFor;

        public readonly List<HangarRow> Rows = new List<HangarRow>();

        /// <summary>A list has arrived, so Rows, Limit and NearChoice are the server's</summary>
        public bool Listed { get; private set; }
        public int Limit { get; private set; }
        public bool NearChoice { get; private set; }

        /// <summary>Why there is no list, or null</summary>
        public string ListRefusal { get; private set; }

        /// <summary>Why there are no details of the selected grid, or null</summary>
        public string InfoRefusal { get; private set; }

        /// <summary>What the last action came to</summary>
        public string Note { get; private set; }
        public bool NoteIsRefusal { get; private set; }

        public HangarRow Selected { get; private set; }

        /// <summary>Waiting for the list or an action. Reading details doesn't hold the player up.</summary>
        public bool Busy
        {
            get { return listWanted || (pendingSeq != 0 && pendingVerb != HangarVerb.Info); }
        }

        public HangarDetails Details
        {
            get
            {
                HangarDetails found;
                return Selected != null && details.TryGetValue(Selected.Id, out found)
                    ? found
                    : null;
            }
        }

        /// <summary>Opening the screen and the Refresh button</summary>
        public void Refresh()
        {
            // An action keeps running, and its answer brings a new list
            if (Busy)
                return;
            Note = null;
            listWanted = true;
        }

        public void Select(HangarRow row)
        {
            if (row == Selected)
                return;
            Selected = row;
            InfoRefusal = null;
            infoAskedFor = null;
        }

        public void Act(HangarVerb verb, string text = null, bool nearPlayer = false)
        {
            if (Busy)
                return;
            Note = null;
            Ask(verb, text, nearPlayer);
            actionSeq = lastSeq;
            actionAnswers = 0;
        }

        /// <summary>Each frame while the screen is open: asks for what is missing</summary>
        public void Update()
        {
            if (pendingSeq != 0 && DateTime.UtcNow > deadline)
                GiveUp();
            if (pendingSeq != 0)
                return;
            if (listWanted)
            {
                listWanted = false;
                Ask(HangarVerb.List);
            }
            else if (Selected != null && Details == null && infoAskedFor != Selected.Id)
            {
                infoAskedFor = Selected.Id;
                Ask(HangarVerb.Info, Selected.Id);
            }
        }

        public void Receive(HangarAnswer answer)
        {
            if (answer.Version != HangarProtocol.Version)
            {
                answer.Done = false;
                answer.Listed = false;
                answer.Details = null;
                answer.Text =
                    "The Hangar mod and this server's Hangar plugin are of different versions. Use !hangar in chat.";
            }

            if (!IsExpected(answer))
                return;
            if (answer.Seq == pendingSeq)
                pendingSeq = 0;

            // An empty list doesn't survive the serializer
            if (answer.Rows == null)
                answer.Rows = new List<HangarRow>();
            answer.Rows.RemoveAll(row =>
                row == null || row.Id == null || row.Id.Length != IdLength
            );

            HangarSession.Log(Describe(answer));
            if (answer.Listed)
                ShowList(answer);
            else if (answer.Details != null)
                details[answer.Details.Id] = answer.Details;
            else if (answer.Seq == actionSeq)
                ShowNote(answer.Text, answer.Done);
            else
                Refuse(answer.Text);
        }

        /// <summary>
        /// The screen only takes answers to its own requests: the one it waits for, and the last action
        /// </summary>
        private bool IsExpected(HangarAnswer answer)
        {
            var isText = !answer.Listed && answer.Details == null;
            if (actionSeq != 0 && answer.Seq == actionSeq)
                return isText && actionAnswers < MaxActionAnswers;
            if (pendingSeq == 0 || answer.Seq != pendingSeq)
                return false;
            // Text instead of what was asked for is a refusal
            return isText
                || (answer.Listed && pendingVerb == HangarVerb.List)
                || (
                    !answer.Listed
                    && pendingVerb == HangarVerb.Info
                    && answer.Details.Id == pendingText
                );
        }

        private static string Describe(HangarAnswer answer)
        {
            return "answer "
                + answer.Seq
                + (answer.Done ? " done: " : " refused: ")
                + (
                    answer.Listed
                        ? "list of "
                            + answer.Rows.Count
                            + ", limit "
                            + answer.Limit
                            + ", near choice "
                            + answer.NearChoice
                    : answer.Details != null ? "details of " + answer.Details.Id
                    : answer.Text
                );
        }

        private void ShowList(HangarAnswer answer)
        {
            var selectedId = Selected == null ? null : Selected.Id;
            Rows.Clear();
            Rows.AddRange(answer.Rows);
            details.Clear();
            Listed = true;
            ListRefusal = null;
            Limit = answer.Limit;
            NearChoice = answer.NearChoice;

            var index = Rows.FindIndex(row => row.Id == selectedId);
            Select(Rows.Count == 0 ? null : Rows[Math.Max(index, 0)]);
        }

        private void ShowNote(string text, bool done)
        {
            var first = actionAnswers++ == 0;
            // Refresh has emptied the note before a late second answer
            Note = first || Note == null ? text : Note + " " + text;
            NoteIsRefusal = !done;
            if (first && done)
                listWanted = true;
        }

        private void Refuse(string text)
        {
            if (pendingVerb == HangarVerb.Info)
            {
                InfoRefusal = text;
                return;
            }
            ListRefusal = text;
            Listed = false;
            Rows.Clear();
            Select(null);
        }

        private void GiveUp()
        {
            pendingSeq = 0;
            const string noAnswer = "The server did not answer.";
            if (pendingVerb == HangarVerb.Info)
                Refuse(noAnswer);
            else if (pendingVerb == HangarVerb.List)
                Refuse(noAnswer + " It may not run the Hangar plugin, or an older version of it.");
            else
            {
                Note = noAnswer + " Refresh the list to see whether it was done.";
                NoteIsRefusal = true;
            }
        }

        private void Ask(HangarVerb verb, string text = null, bool nearPlayer = false)
        {
            pendingSeq = ++lastSeq;
            pendingVerb = verb;
            pendingText = text;
            var wait =
                verb == HangarVerb.List || verb == HangarVerb.Info ? ReadTimeout : ActionTimeout;
            deadline = DateTime.UtcNow + wait;
            MyAPIGateway.Multiplayer.SendMessageToServer(
                HangarProtocol.Channel,
                MyAPIGateway.Utilities.SerializeToBinary(
                    new HangarRequest
                    {
                        Tag = HangarProtocol.RequestTag,
                        Version = HangarProtocol.Version,
                        Seq = pendingSeq,
                        Verb = verb,
                        Text = text,
                        NearPlayer = nearPlayer,
                    }
                )
            );
        }
    }
}
