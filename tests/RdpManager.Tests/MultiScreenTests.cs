using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Più schermi per connessione (1.20.1): disegno degli schermi nella finestra della connessione (scelte, clic, riepilogo),
/// menu «Schermi» in alto e nella barra della sessione (uno, tutti, schermi spuntati) e schermo intero vero. La finestra del
/// programma non si allarga più (l'estensione della 1.20.0 è stata tolta: le impostazioni salvate con lei si aprono ancora).
/// Schermi e host inventati.
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class MultiScreenTests : IDisposable
{
    private static readonly ScreenInfo Left = new(@"\\.\DISPLAY1", new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1040), true);
    private static readonly ScreenInfo Right = new(@"\\.\DISPLAY2", new Rectangle(1920, 0, 2560, 1440), new Rectangle(1920, 0, 2560, 1400), false);
    private static readonly ScreenInfo[] Two = [Left, Right];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerMulti-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = StaTestRunner.Create(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(StaTestRunner.LimitSeconds)), "La prova UI non è terminata in tempo");
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private static void Ok(ConnectionDialog dlg) =>
        typeof(ConnectionDialog).GetMethod("OnOk", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dlg, [null, EventArgs.Empty]);

    private static RdpConnection Valid(MonitorMode mode = MonitorMode.Single) =>
        new() { Name = "Uno", Host = "host-inesistente.invalid", MonitorMode = mode };

    // ---------- Core ----------

    [Fact]
    public void ShortDescription_SaysWhichScreensTheConnectionUses()
    {
        var c = Valid();
        Assert.Equal("1", MainForm.ShortDescription(c, Two));
        c.MonitorMode = MonitorMode.All;
        Assert.Equal("tutti (2)", MainForm.ShortDescription(c, Two));
        c.MonitorMode = MonitorMode.Selected;
        c.SelectedMonitors = [1];
        c.SelectedMonitorDevices = [@"\\.\DISPLAY2"];
        Assert.Equal("2", MainForm.ShortDescription(c, Two));
        c.MonitorMode = MonitorMode.All;
        Assert.Equal("1", MainForm.ShortDescription(c, [Left]));
    }

    [Fact]
    public void TogglingScreens_ChoosesThem_NoneIsOneScreen_AllIsAllScreens()
    {
        ScreenInfo third = new(@"\\.\DISPLAY3", new Rectangle(4480, 0, 1920, 1080), new Rectangle(4480, 0, 1920, 1040), false);
        ScreenInfo[] three = [Left, Right, third];
        var c = Valid();
        Assert.True(MainForm.ApplyScreenToggle(c, three, 1));
        Assert.Equal(MonitorMode.Selected, c.MonitorMode);
        Assert.Equal([1], c.SelectedMonitors);
        Assert.True(MainForm.ApplyScreenToggle(c, three, 2));
        Assert.Equal([1, 2], c.SelectedMonitors);
        Assert.Equal([@"\\.\DISPLAY2", @"\\.\DISPLAY3"], c.SelectedMonitorDevices);
        Assert.True(MonitorSelection.Resolve(three, c).UseMultimon);
        Assert.True(MainForm.ApplyScreenToggle(c, three, 0));
        Assert.Equal(MonitorMode.All, c.MonitorMode);

        var d = Valid(MonitorMode.Selected);
        d.SelectedMonitors = [0];
        Assert.True(MainForm.ApplyScreenToggle(d, three, 0));
        Assert.Equal(MonitorMode.Single, d.MonitorMode);
        Assert.False(MainForm.ApplyScreenToggle(d, three, 7));
    }

    [Fact]
    public void SettingsSavedBy120WithTheProgramExtended_StillLoad()
    {
        var store = StoreWith(Valid());
        string path = Path.Combine(_dir, "connections.json");
        string json = File.ReadAllText(path);
        string patched = System.Text.RegularExpressions.Regex.Replace(json, @"""settings""\s*:\s*\{", @"""settings"": { ""extendAcrossScreens"": true,", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.NotEqual(json, patched);
        File.WriteAllText(path, patched);
        Assert.Single(store.Load().Connections);
    }

    [Fact]
    public void ExtendScreens_IsAFullScreenBarAction()
    {
        Assert.Contains(SessionBarAction.ExtendScreens, FullScreenBarLayout.SessionActions);
        Assert.Equal("Schermo intero su più schermi", FullScreenBarSettings.Describe(SessionBarAction.ExtendScreens));
    }

    // ---------- finestra della connessione ----------

    [Fact]
    public void Preview_FollowsTheChoice_AndTheSummarySaysWhatHappens()
    {
        OnSta(() =>
        {
            using var dlg = new ConnectionDialog(Valid(), [], "T", screens: Two);
            Assert.Equal([0], dlg.Preview.Used.Order().ToArray());
            Assert.Equal("La sessione usa lo schermo 1.", dlg.MonitorSummaryText);
            Assert.Equal("Tutti gli schermi, a schermo intero", dlg.MonitorAll.Text);

            dlg.MonitorAll.Checked = true;
            Assert.Equal([0, 1], dlg.Preview.Used.Order().ToArray());
            Assert.Equal("Schermo intero sugli schermi 1 e 2: il PC remoto vede 2 monitor.", dlg.MonitorSummaryText);

            dlg.MonitorSelected.Checked = true;
            Assert.Empty(dlg.Preview.Used);
            Assert.Equal("Nessuno schermo scelto: spuntane almeno uno.", dlg.MonitorSummaryText);
        });
    }

    [Fact]
    public void ClickingAScreen_SwitchesToChosenScreens_StartingFromWhatWasShown()
    {
        OnSta(() =>
        {
            var c = Valid();
            using (var dlg = new ConnectionDialog(c, [], "T", screens: Two))
            {
                var click = typeof(ConnectionDialog).GetMethod("OnPreviewClicked", BindingFlags.Instance | BindingFlags.NonPublic)!;
                click.Invoke(dlg, [1]); // da «un solo schermo» (il principale) si aggiunge il secondo
                Assert.True(dlg.MonitorSelected.Checked);
                Assert.Equal([true, true], dlg.MonitorBoxes.Select(b => b.Checked).ToArray());
                click.Invoke(dlg, [0]); // e si toglie il primo
                Assert.Equal([1], dlg.Preview.Used.ToArray());
                Ok(dlg);
            }
            Assert.Equal(MonitorMode.Selected, c.MonitorMode);
            Assert.Equal([1], c.SelectedMonitors);
            Assert.Equal([@"\\.\DISPLAY2"], c.SelectedMonitorDevices);
        });
    }

    [Fact]
    public void WithOneScreen_ThePreviewIsNotClickable_AndExplainsHowToExtend()
    {
        OnSta(() =>
        {
            using var dlg = new ConnectionDialog(Valid(MonitorMode.All), [], "T", screens: [Left]);
            Assert.StartsWith("C'è un solo schermo collegato", dlg.MonitorSummaryText);
            Assert.Equal(Cursors.Default, dlg.Preview.Cursor);
        });
    }

    [RealScreenFact] // la finestra non può essere più grande dello schermo vero
    public void ScreensSection_IsTheFirstCardOnTheRight_AndVisibleWithoutScrolling()
    {
        OnSta(() =>
        {
            TouchUi.WorkAreaForTests = new Rectangle(0, 0, 1366, 728);
            try
            {
                using var dlg = new ConnectionDialog(Valid(), [], "Modifica", screens: Two) { StartPosition = FormStartPosition.Manual };
                dlg.Show();
                Application.DoEvents();
                var preview = dlg.Preview;
                var onScreen = dlg.RectangleToClient(preview.RectangleToScreen(preview.ClientRectangle));
                Assert.True(dlg.ClientRectangle.Contains(onScreen), $"il disegno degli schermi {onScreen} non si vede in {dlg.ClientRectangle}");
                var title = preview.Parent!.Parent!.Controls.OfType<Label>().First();
                Assert.Equal("Schermi", title.Text);
                dlg.Close();
            }
            finally
            {
                TouchUi.WorkAreaForTests = null;
            }
        });
    }

    [Fact]
    public void OnASmallScreen_OneColumn_WithScreensRightAfterConnection()
    {
        OnSta(() =>
        {
            TouchUi.WorkAreaForTests = new Rectangle(0, 0, 685, 325);
            try
            {
                using var dlg = new ConnectionDialog(Valid(), [], "Modifica", screens: Two) { StartPosition = FormStartPosition.Manual };
                dlg.Show();
                Application.DoEvents();
                Assert.True(dlg.IsNarrowLayout);
                var column = dlg.Preview.Parent!.Parent!.Parent!;
                var titles = column.Controls.Cast<Control>().Select(c => c.Controls.OfType<Label>().First().Text).ToList();
                Assert.Equal(["Connessione", "Schermi"], titles.Take(2));
                Assert.Equal(6, titles.Count);
                dlg.Close();
            }
            finally
            {
                TouchUi.WorkAreaForTests = null;
            }
        });
    }

    // ---------- finestra principale ----------

    private ConnectionStore StoreWith(params RdpConnection[] connections)
    {
        Directory.CreateDirectory(_dir);
        var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
        var doc = new ConnectionsDocument();
        doc.Connections.AddRange(connections);
        store.Save(doc);
        return store;
    }

    [Fact]
    public void ScreensButton_IsOnTheRightOfTheMainMenu_AndWithoutAConnectionSaysToChooseOne()
    {
        var store = StoreWith(Valid());
        OnSta(() =>
        {
            using var form = new MainForm(store);
            Assert.Contains(form.ScreensButton, form.MainMenuStrip!.Items.Cast<ToolStripItem>());
            Assert.Equal(ToolStripItemAlignment.Right, form.ScreensButton.Alignment);
            Assert.StartsWith("Schermi", form.ScreensButton.Text);

            var items = new ToolStripMenuItem().DropDownItems;
            form.FillScreensMenu(items, null);
            var names = items.OfType<ToolStripMenuItem>().Select(i => i.Name).ToList();
            Assert.DoesNotContain("extendProgram", names); // il programma non si allarga più
            if (names.Contains("noTarget"))
                Assert.Single(names);
        });
    }

    [Fact]
    public void SessionBar_HasTheScreensMenu_WithTheConnectionChoices_ThatAreSaved()
    {
        var c = Valid();
        var store = StoreWith(c);
        OnSta(() =>
        {
            using var form = new MainForm(store);
            var conn = form.Document.Connections[0];
            var view = new RdpSessionView(conn);
            Assert.Equal("Schermi", view.ScreensButton.Text);

            var items = new ToolStripMenuItem().DropDownItems;
            form.FillScreensMenu(items, view);
            var names = items.OfType<ToolStripMenuItem>().Select(i => i.Name).ToList();
            Assert.Contains("modeSingle", names);
            Assert.Contains("modeAll", names);
            Assert.Contains("chooseScreens", names);
            Assert.DoesNotContain("nativeMultiScreen", names); // sessione non connessa su più schermi
            Assert.Equal(Screen.AllScreens.Length > 1, names.Contains("screen0"));
            Assert.True(items.OfType<ToolStripMenuItem>().Single(i => i.Name == "modeSingle").Checked);
            Assert.Equal($"Connessione «{conn.DisplayName}»", items.OfType<ToolStripMenuItem>().Single(i => i.Name == "targetHeader").Text);

            form.SetMonitorMode(conn, view, MonitorMode.All);
            Assert.Equal(MonitorMode.All, store.Load().Connections[0].MonitorMode);
            Assert.Equal(SessionState.Idle, view.State); // non era aperta: nessuna riconnessione
            view.Dispose();
        });
    }

    [Fact]
    public void FullScreenOnSeveralScreens_WithOneScreen_LeavesTheConnectionAlone()
    {
        if (Screen.AllScreens.Length > 1)
            return; // con due schermi veri la sessione si riconnetterebbe: la prova riguarda il PC con uno schermo solo
        var store = StoreWith(Valid());
        OnSta(() =>
        {
            using var form = new MainForm(store);
            var conn = form.Document.Connections[0];
            using var view = new RdpSessionView(conn);
            form.NativeMultiScreen(view);
            Assert.Equal(MonitorMode.Single, conn.MonitorMode);
            Assert.False(view.InControlFullScreen);
        });
    }
}
