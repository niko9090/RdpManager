using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Più schermi (1.20): area estesa del programma, impostazione solo di questo PC, disegno degli schermi nella finestra
/// della connessione (scelte, clic, riepilogo) e menu «Schermi» in alto e nella barra della sessione.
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
    public void ExtendedBounds_CoversAllWorkingAreas_OrAllScreensInFullScreen()
    {
        Assert.Equal(new Rectangle(0, 0, 4480, 1400), MonitorLayout.ExtendedBounds(Two, fullScreen: false));
        Assert.Equal(new Rectangle(0, 0, 4480, 1440), MonitorLayout.ExtendedBounds(Two, fullScreen: true));
        Assert.Null(MonitorLayout.ExtendedBounds([Left], fullScreen: false));
        Assert.Null(MonitorLayout.ExtendedBounds([], fullScreen: true));
    }

    [Fact]
    public void ExtendSetting_StaysOnThisPc()
    {
        var mine = new AppSettings { ExtendAcrossScreens = true };
        Assert.False(mine.ForExport().ExtendAcrossScreens);
        var other = new AppSettings { ExtendAcrossScreens = false };
        mine.ApplyPortable(other);
        Assert.True(mine.ExtendAcrossScreens);
        Assert.True(mine.Clone().ExtendAcrossScreens);
    }

    [Fact]
    public void ExtendScreens_IsAFullScreenBarAction()
    {
        Assert.Contains(SessionBarAction.ExtendScreens, FullScreenBarLayout.SessionActions);
        Assert.Equal("Estendi su tutti gli schermi", FullScreenBarSettings.Describe(SessionBarAction.ExtendScreens));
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
            Assert.Equal("Estendi su tutti gli schermi", dlg.MonitorAll.Text);

            dlg.MonitorAll.Checked = true;
            Assert.Equal([0, 1], dlg.Preview.Used.Order().ToArray());
            Assert.Equal("A schermo intero la sessione si estende sugli schermi 1 e 2: 4480×1440.", dlg.MonitorSummaryText);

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

    [Fact]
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
    public void ScreensButton_IsOnTheRightOfTheMainMenu_AndOfferstoExtend()
    {
        var c = Valid();
        var store = StoreWith(c);
        OnSta(() =>
        {
            using var form = new MainForm(store);
            Assert.Contains(form.ScreensButton, form.MainMenuStrip!.Items.Cast<ToolStripItem>());
            Assert.Equal(ToolStripItemAlignment.Right, form.ScreensButton.Alignment);
            Assert.StartsWith("Schermi", form.ScreensButton.Text);

            var items = new ToolStripMenuItem().DropDownItems;
            form.FillScreensMenu(items, null);
            var extend = items.OfType<ToolStripMenuItem>().Single(i => i.Name == "extendProgram");
            Assert.StartsWith("Estendi il programma su tutti gli schermi", extend.Text);
            Assert.Equal(Screen.AllScreens.Length > 1, extend.Enabled);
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
            Assert.Contains("nativeMultiScreen", names);
            Assert.True(items.OfType<ToolStripMenuItem>().Single(i => i.Name == "modeSingle").Checked);

            form.SetMonitorMode(conn, view, MonitorMode.All);
            Assert.Equal(MonitorMode.All, store.Load().Connections[0].MonitorMode);
            view.Dispose();
        });
    }

    [Fact]
    public void ExtendWithOneScreen_DoesNothing_AndSaysWhy()
    {
        if (Screen.AllScreens.Length > 1)
            return; // con due schermi veri l'estensione funziona: la prova riguarda il PC con uno schermo solo
        var store = StoreWith(Valid());
        OnSta(() =>
        {
            using var form = new MainForm(store);
            form.SetExtended(true);
            Assert.False(form.Document.Settings.ExtendAcrossScreens);
            Assert.False(form.IsExtended);
        });
    }
}
