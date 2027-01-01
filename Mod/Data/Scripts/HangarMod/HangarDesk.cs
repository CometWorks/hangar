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

        private readonly Dictionary<string, HangarDetails> details =
            new Dictionary<string, HangarDetails>();

        private int lastSeq;
        private int pendingSeq;
        private HangarVerb pendingVerb;
        private DateTime deadline;
        private bool listWanted;

        // The last save, load, undo or remove: its answers go to the note, also late and further ones
        private int actionSeq;
        private bool actionAnswered;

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
            actionAnswered = false;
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
            var awaited = answer.Seq == pendingSeq;
            if (awaited)
                pendingSeq = 0;

            if (answer.Version != HangarProtocol.Version)
            {
                answer.Done = false;
                answer.Text =
                    "The Hangar mod and this server's Hangar plugin are of different versions. Use !hangar in chat.";
            }

            HangarSession.Log(Describe(answer));
            if (answer.Listed)
            {
                if (awaited)
                    ShowList(answer);
            }
            else if (answer.Details != null)
            {
                if (answer.Details.Id != null)
                    details[answer.Details.Id] = answer.Details;
            }
            else if (answer.Seq == actionSeq)
                ShowNote(answer.Text, answer.Done);
            else if (awaited)
                Refuse(answer.Text);
        }

        private static string Describe(HangarAnswer answer)
        {
            return "answer "
                + answer.Seq
                + (answer.Done ? " done: " : " refused: ")
                + (
                    answer.Listed
                        ? "list of "
                            + (answer.Rows == null ? 0 : answer.Rows.Count)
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
            // An empty list doesn't survive the serializer
            if (answer.Rows != null)
                Rows.AddRange(answer.Rows);
            Listed = true;
            ListRefusal = null;
            Limit = answer.Limit;
            NearChoice = answer.NearChoice;

            var index = Rows.FindIndex(row => row.Id == selectedId);
            Select(Rows.Count == 0 ? null : Rows[Math.Max(index, 0)]);
        }

        private void ShowNote(string text, bool done)
        {
            // After a load there may be a second answer, on how to undo it
            Note = actionAnswered ? Note + " " + text : text;
            NoteIsRefusal = !done;
            if (!actionAnswered && done)
                listWanted = true;
            actionAnswered = true;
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
