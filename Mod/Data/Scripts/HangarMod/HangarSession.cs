using System;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace HangarMod
{
    /// <summary>
    /// Opens the screen on /hangar. Runs on the clients only: the server side is the Hangar plugin.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class HangarSession : MySessionComponentBase
    {
        private const string Command = "/hangar";

        private HangarDesk desk;
        private HangarWindow window;
        private bool open;

        public override void BeforeStart()
        {
            if (MyAPIGateway.Utilities.IsDedicated)
                return;
            desk = new HangarDesk();
            window = new HangarWindow(desk);
            MyAPIGateway.Utilities.MessageEntered += OnMessageEntered;
            MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(
                HangarProtocol.Channel,
                OnMessage
            );
        }

        protected override void UnloadData()
        {
            if (desk == null)
                return;
            MyAPIGateway.Utilities.MessageEntered -= OnMessageEntered;
            MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(
                HangarProtocol.Channel,
                OnMessage
            );
            desk = null;
            window = null;
        }

        public override void UpdateAfterSimulation()
        {
            if (!open)
                return;
            // Not from the chat handler: the chat screen is still closing there
            open = false;
            desk.Refresh();
            window.Open();
        }

        private void OnMessageEntered(string text, ref bool sendToOthers)
        {
            if (!string.Equals(text.Trim(), Command, StringComparison.OrdinalIgnoreCase))
                return;
            sendToOthers = false;
            open = true;
        }

        private void OnMessage(ushort channel, byte[] message, ulong sender, bool fromServer)
        {
            if (!fromServer)
                return;
            HangarAnswer answer;
            try
            {
                answer = MyAPIGateway.Utilities.SerializeFromBinary<HangarAnswer>(message);
            }
            catch (Exception)
            {
                // Another mod's message on the same channel
                return;
            }
            if (answer != null && answer.Tag == HangarProtocol.AnswerTag)
                desk.Receive(answer);
        }

        public static void Log(string text)
        {
            MyLog.Default.WriteLineAndConsole("Hangar mod: " + text);
        }
    }
}
