using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.ModAPI;
using VRage.Input;
using VRage.Utils;
using VRageMath;

namespace HangarMod
{
    /// <summary>
    /// The screen. Each frame draws everything from the desk's state, and a button that is drawn under a
    /// click acts at once, so there are no controls to keep in step with the state.
    /// </summary>
    public class HangarWindow : MyModScreen
    {
        // The layout is in the pixels of a 1440x1080 screen, the shape of the game's GUI area
        private static readonly Vector2 Layout = new Vector2(1440, 1080);
        private const float RowHeight = 40;
        private const float TextScale = 0.72f;
        private const string Font = "White";
        private const int MaxNameLength = 128;

        // Frames a held Backspace waits before it repeats
        private const int RepeatDelay = 25;

        private static readonly MyStringId Square = MyStringId.GetOrCompute("SquareSimple");

        private static readonly RectangleF Table = new RectangleF(80, 180, 850, 560);
        private static readonly RectangleF Panel = new RectangleF(950, 180, 410, 560);
        private static readonly RectangleF Field = new RectangleF(290, 830, 500, 44);
        private static readonly RectangleF Popup = new RectangleF(370, 400, 700, 260);

        // Left edges of the columns. Numbers are aligned to the right edge, which is the next one's left.
        private static readonly float[] Columns = { 92, 440, 530, 640, 750, 930 };

        private static readonly Color TextColor = new Color(220, 235, 245);
        private static readonly Color DimColor = new Color(140, 165, 180);
        private static readonly Color GoodColor = new Color(130, 220, 140);
        private static readonly Color BadColor = new Color(255, 150, 110);
        private static readonly Color BackColor = new Color(12, 20, 26, 200);
        private static readonly Color ButtonColor = new Color(50, 75, 90);
        private static readonly Color HoverColor = new Color(75, 115, 135);
        private static readonly Color OffColor = new Color(30, 42, 50);
        private static readonly Color SelectedColor = new Color(45, 95, 120);

        private readonly HangarDesk desk;
        private readonly StringBuilder measured = new StringBuilder();

        private float alpha;
        private Vector2 cursor;
        private bool clicked;
        private bool rightClicked;

        private int firstRow;
        private string gridName = "";
        private bool typing;
        private int backspaceFrames;
        private HangarRow removing;
        private bool menuOpen;
        private HangarRow menuRow;
        private Vector2 menuAt;

        public HangarWindow(HangarDesk desk)
            : base("Hangar", new Vector2(0.5f, 0.5f), new Vector2(0.94f, 0.9f), Vector4.One)
        {
            this.desk = desk;
            CloseButtonEnabled = true;
            EnabledBackgroundFade = true;
        }

        protected override void OnOpened()
        {
            typing = false;
            removing = null;
            menuOpen = false;
            clicked = false;
            rightClicked = false;
            firstRow = 0;
            HangarSession.Log("screen open");
        }

        protected override void OnClosed(bool isUnloading)
        {
            HangarSession.Log("screen closed");
        }

        protected override void OnUpdate(bool hasFocus)
        {
            desk.Update();
        }

        protected override bool OnCancelling()
        {
            var input = MyAPIGateway.Input;
            // The close button is the screen's only control, so it has the focus and takes the
            // keys that click a focused button: the ones a player types a name with
            if (IsKeyUsed(input, MyKeys.Space) || IsKeyUsed(input, MyKeys.Enter))
                return false;
            // Escape leaves what is on top first. The mouse on the close button closes the screen.
            if (!input.IsNewKeyPressed(MyKeys.Escape))
                return true;
            if (!typing && !menuOpen && removing == null)
                return true;
            typing = false;
            menuOpen = false;
            removing = null;
            return false;
        }

        private static bool IsKeyUsed(VRage.ModAPI.IMyInput input, MyKeys key)
        {
            return input.IsNewKeyPressed(key) || input.IsNewKeyReleased(key);
        }

        protected override void OnHandleInput()
        {
            var input = MyAPIGateway.Input;
            // Kept for the next draw, which knows what is under the cursor
            clicked |= input.IsNewLeftMousePressed();
            rightClicked |= input.IsNewRightMousePressed();
            if (!menuOpen && removing == null)
                firstRow -= Math.Sign(input.DeltaMouseScrollWheelValue());
            if (typing)
                Type(input);
        }

        private void Type(VRage.ModAPI.IMyInput input)
        {
            foreach (var character in input.TextInput)
                if (!char.IsControl(character) && gridName.Length < MaxNameLength)
                    gridName += character;

            backspaceFrames = input.IsKeyPress(MyKeys.Back) ? backspaceFrames + 1 : 0;
            if (
                gridName.Length > 0
                && (
                    backspaceFrames == 1
                    || backspaceFrames > RepeatDelay && backspaceFrames % 2 == 0
                )
            )
                gridName = gridName.Substring(0, gridName.Length - 1);

            if (input.IsNewKeyPressed(MyKeys.Enter))
                Save();
        }

        private void Save()
        {
            if (desk.Busy)
                return;
            typing = false;
            desk.Act(HangarVerb.Save, gridName.Trim());
            gridName = "";
        }

        private void Load(HangarRow row, bool nearPlayer)
        {
            desk.Act(HangarVerb.Load, row.Id, nearPlayer);
        }

        // --- drawing ---

        protected override void OnDraw(float transitionAlpha)
        {
            alpha = transitionAlpha;
            // No cursor with a gamepad in use: nothing is under it then
            Vector2 position;
            cursor = MyScreenSpace.TryGetCursorPosition(out position)
                ? position * Layout
                : new Vector2(float.MinValue);

            // What is on top takes the cursor and the clicks from what is below
            var realCursor = cursor;
            var realClicked = clicked;
            var covered = menuOpen || removing != null;
            if (covered)
            {
                cursor = new Vector2(float.MinValue);
                clicked = false;
                rightClicked = false;
            }

            DrawTop();
            DrawTable();
            DrawDetails();
            DrawButtons();
            DrawSave();
            DrawNote();

            if (covered)
            {
                cursor = realCursor;
                clicked = realClicked;
                if (removing != null)
                    DrawPopup();
                else
                    DrawMenu();
            }
            clicked = false;
            rightClicked = false;
        }

        private void DrawTop()
        {
            Text("Hangar", 80, 100, TextColor, 1.1f);
            if (!desk.Listed)
                return;
            var slots =
                desk.Limit > 0
                    ? desk.Rows.Count + " of " + desk.Limit + " slots used"
                    : desk.Rows.Count + (desk.Rows.Count == 1 ? " grid stored" : " grids stored");
            Text(
                slots,
                Table.Right,
                112,
                desk.Limit > 0 && desk.Rows.Count >= desk.Limit ? BadColor : DimColor,
                TextScale,
                right: true
            );
        }

        private void DrawTable()
        {
            Fill(Table, BackColor);
            var y = Table.Y + 6;
            Text("Name", Columns[0], y, DimColor);
            Text("Grids", Columns[2] - 12, y, DimColor, right: true);
            Text("Blocks", Columns[3] - 12, y, DimColor, right: true);
            Text("PCU", Columns[4] - 12, y, DimColor, right: true);
            Text("Saved (UTC)", Columns[4] + 8, y, DimColor);

            var top = Table.Y + RowHeight;
            if (desk.Rows.Count == 0)
            {
                var text =
                    desk.ListRefusal
                    ?? (
                        desk.Listed
                            ? "Your hangar is empty. Look at a grid of yours and click Save, or type its name below."
                            : "Reading your hangar..."
                    );
                Paragraph(
                    text,
                    Columns[0],
                    top + 10,
                    Table.Width - 24,
                    desk.ListRefusal == null ? TextColor : BadColor
                );
            }

            var visible = (int)((Table.Bottom - top) / RowHeight);
            firstRow = Math.Max(0, Math.Min(firstRow, desk.Rows.Count - visible));
            for (var i = 0; i < visible && firstRow + i < desk.Rows.Count; i++)
                DrawRow(
                    desk.Rows[firstRow + i],
                    new RectangleF(Table.X, top + i * RowHeight, Table.Width, RowHeight - 2)
                );
            if (desk.Rows.Count > visible)
            {
                var track = Table.Bottom - top;
                var part = track / desk.Rows.Count;
                Fill(
                    new RectangleF(Table.Right - 6, top + firstRow * part, 6, visible * part),
                    HoverColor
                );
            }

            if (rightClicked && Table.Contains(cursor.X, cursor.Y))
                OpenMenu(null);
        }

        private void DrawRow(HangarRow row, RectangleF area)
        {
            var hover = area.Contains(cursor.X, cursor.Y);
            if (row == desk.Selected)
                Fill(area, SelectedColor);
            else if (hover)
                Fill(area, OffColor);

            var y = area.Y + 6;
            Text(Fit(row.Name, Columns[1] - Columns[0] - 8), Columns[0], y, TextColor);
            Text(row.Grids.ToString(), Columns[2] - 12, y, TextColor, right: true);
            Text(row.Blocks.ToString(), Columns[3] - 12, y, TextColor, right: true);
            Text(row.Pcu.ToString(), Columns[4] - 12, y, TextColor, right: true);
            Text(ShortDate(row.Saved), Columns[4] + 8, y, TextColor);

            if (hover && (clicked || rightClicked))
                desk.Select(row);
            if (hover && rightClicked)
                OpenMenu(row);
        }

        private void DrawDetails()
        {
            Fill(Panel, BackColor);
            var row = desk.Selected;
            if (row == null)
                return;

            var x = Panel.X + 16;
            var width = Panel.Width - 32;
            var y = Panel.Y + 12;
            y = Paragraph(row.Name, x, y, width, TextColor, 0.85f) + 10;
            y = Detail("Saved", row.Saved, y);
            y = Detail("Blocks", row.Blocks.ToString(), y);
            y = Detail("PCU", row.Pcu.ToString(), y);

            var details = desk.Details;
            if (details == null)
                Paragraph(
                    desk.InfoRefusal ?? "Reading the details...",
                    x,
                    y + 10,
                    width,
                    desk.InfoRefusal == null ? DimColor : BadColor
                );
            else
            {
                y = Detail("Kind", details.Kind, y);
                y = Detail("Grids", row.Grids.ToString(), y);
                y = Detail(
                    "",
                    details.Static
                        + " static, "
                        + details.Large
                        + " large, "
                        + details.Small
                        + " small",
                    y
                );
                y = Detail("Owner", details.Owner, y);
                y = Detail("Saved at", "X " + details.X.ToString("0"), y);
                y = Detail("", "Y " + details.Y.ToString("0"), y);
                y = Detail("", "Z " + details.Z.ToString("0"), y);
                if (!string.IsNullOrEmpty(row.Zone))
                    y = Detail("Zone", row.Zone, y);
            }
            Text("Id " + row.Id.Substring(0, 8), x, Panel.Bottom - 38, DimColor);
        }

        private float Detail(string label, string value, float y)
        {
            const float labelWidth = 105;
            Text(label, Panel.X + 16, y, DimColor);
            Text(
                Fit(value ?? "", Panel.Width - labelWidth - 32),
                Panel.X + 16 + labelWidth,
                y,
                TextColor
            );
            return y + 34;
        }

        private void DrawButtons()
        {
            const float y = 760;
            var row = desk.Selected;
            var ready = row != null && !desk.Busy;
            if (Button("Load", 80, y, 150, ready))
                Load(row, false);
            var x = 245f;
            if (desk.NearChoice)
            {
                if (Button("Load near me", x, y, 210, ready))
                    Load(row, true);
                x += 225;
            }
            if (Button("Remove...", x, y, 160, ready))
                removing = row;
            if (Button("Undo last load", x + 175, y, 220, !desk.Busy))
                desk.Act(HangarVerb.Undo);
            if (Button("Refresh", Panel.Right - 150, y, 150, !desk.Busy))
                desk.Refresh();
        }

        private void DrawSave()
        {
            Text("Save a grid", 80, Field.Y + 9, TextColor);
            var hover = Field.Contains(cursor.X, cursor.Y);
            if (clicked)
                typing = hover;
            Fill(Field, typing ? HoverColor : ButtonColor);
            Fill(
                new RectangleF(Field.X + 2, Field.Y + 2, Field.Width - 4, Field.Height - 4),
                OffColor
            );

            var y = Field.Y + 9;
            if (gridName.Length == 0 && !typing)
                Text("The grid you look at, or type a name", Field.X + 12, y, DimColor);
            else
            {
                // The end of a long name stays in view, as that is where the player types
                var shown = gridName;
                while (shown.Length > 0 && Width(shown, TextScale) > Field.Width - 30)
                    shown = shown.Substring(1);
                Text(typing ? shown + "_" : shown, Field.X + 12, y, TextColor);
            }
            if (Button("Save", Field.Right + 15, Field.Y, 150, !desk.Busy))
                Save();
        }

        private void DrawNote()
        {
            var text = desk.Note;
            var color = desk.NoteIsRefusal ? BadColor : GoodColor;
            if (text == null && desk.Busy)
            {
                text = "Waiting for the server...";
                color = DimColor;
            }
            if (text != null)
                Paragraph(text, 80, 888, Panel.Right - 80, color);
        }

        private void DrawPopup()
        {
            Fill(Grow(Popup, 2), HoverColor);
            Fill(Popup, new Color(18, 28, 36));
            var x = Popup.X + 30;
            Text("Remove this grid from the hangar?", x, Popup.Y + 24, TextColor, 0.85f);
            Text(Fit(removing.Name, Popup.Width - 60), x, Popup.Y + 74, TextColor);
            Text("It is deleted for good.", x, Popup.Y + 112, BadColor);

            var y = Popup.Bottom - 74;
            if (Button("Remove", x, y, 180, !desk.Busy))
            {
                desk.Act(HangarVerb.Remove, removing.Id);
                removing = null;
            }
            else if (Button("Cancel", Popup.Right - 210, y, 180, true))
                removing = null;
        }

        private void OpenMenu(HangarRow row)
        {
            rightClicked = false;
            typing = false;
            menuOpen = true;
            menuRow = row;
            menuAt = cursor;
        }

        private void DrawMenu()
        {
            const float width = 320;
            var row = menuRow;
            var items = new List<string>();
            if (row != null)
            {
                items.Add("Load");
                if (desk.NearChoice)
                    items.Add("Load near me");
                items.Add("Remove...");
            }
            items.Add("Undo last load");
            items.Add("Save the grid I look at");

            var area = new RectangleF(
                Math.Min(menuAt.X, Panel.Right - width),
                Math.Min(menuAt.Y, 980 - items.Count * 44),
                width,
                items.Count * 44
            );
            Fill(Grow(area, 2), HoverColor);
            string chosen = null;
            for (var i = 0; i < items.Count; i++)
                if (Button(items[i], area.X, area.Y + i * 44, width, !desk.Busy))
                    chosen = items[i];

            // A click anywhere closes the menu
            if (!clicked)
                return;
            menuOpen = false;
            switch (chosen)
            {
                case "Load":
                    Load(row, false);
                    break;
                case "Load near me":
                    Load(row, true);
                    break;
                case "Remove...":
                    removing = row;
                    break;
                case "Undo last load":
                    desk.Act(HangarVerb.Undo);
                    break;
                case "Save the grid I look at":
                    desk.Act(HangarVerb.Save);
                    break;
            }
        }

        // --- parts ---

        private bool Button(string text, float x, float y, float width, bool enabled)
        {
            var area = new RectangleF(x, y, width, 44);
            var hover = enabled && area.Contains(cursor.X, cursor.Y);
            Fill(
                area,
                !enabled ? OffColor
                    : hover ? HoverColor
                    : ButtonColor
            );
            Text(
                text,
                x + (width - Width(text, TextScale)) / 2,
                y + 9,
                enabled ? TextColor : DimColor
            );
            return hover && clicked;
        }

        private void Fill(RectangleF area, Color color)
        {
            MyScreenSpaceSprite.Draw(
                Square,
                area.Position / Layout,
                area.Size / Layout,
                color * alpha
            );
        }

        private void Text(
            string text,
            float x,
            float y,
            Color color,
            float scale = TextScale,
            bool right = false
        )
        {
            MyScreenSpaceText.Draw(
                Font,
                text,
                new Vector2(x, y) / Layout,
                scale,
                color * alpha,
                right
                    ? MyGuiDrawAlignEnum.HORISONTAL_RIGHT_AND_VERTICAL_TOP
                    : MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP
            );
        }

        /// <summary>Draws the text in lines that fit the width, and returns where the next one goes</summary>
        private float Paragraph(
            string text,
            float x,
            float y,
            float width,
            Color color,
            float scale = TextScale
        )
        {
            var step = MyScreenSpaceText.GetLineHeight(Font, scale) * Layout.Y;
            var line = "";
            foreach (var word in text.Split(' ', '\n'))
            {
                var longer = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && Width(longer, scale) > width)
                {
                    Text(Fit(line, width, scale), x, y, color, scale);
                    y += step;
                    longer = word;
                }
                line = longer;
            }
            Text(Fit(line, width, scale), x, y, color, scale);
            return y + step;
        }

        private string Fit(string text, float width, float scale = TextScale)
        {
            if (string.IsNullOrEmpty(text) || Width(text, scale) <= width)
                return text ?? "";
            measured.Clear().Append(text);
            var count = MyScreenSpaceText.GetCharsThatFit(
                Font,
                measured,
                scale,
                (width - Width("...", scale)) / Layout.X
            );
            return text.Substring(0, Math.Min(count, text.Length)) + "...";
        }

        private static float Width(string text, float scale)
        {
            return MyScreenSpaceText.Measure(Font, text, scale).X * Layout.X;
        }

        private static RectangleF Grow(RectangleF area, float by)
        {
            return new RectangleF(
                area.X - by,
                area.Y - by,
                area.Width + 2 * by,
                area.Height + 2 * by
            );
        }

        // "2027-01-01 12:34:56Z" without the seconds, which the details show
        private static string ShortDate(string date)
        {
            return date != null && date.Length >= 16 ? date.Substring(0, 16) : date ?? "";
        }
    }
}
