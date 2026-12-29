// Lector de Techo (Call Wall), Piso (Put Wall) y Flip de GammaContext para
// SmoothTrendCloud. Todo por reflexión, sin referenciar la DLL del proveedor:
// el indicador compila y funciona igual en equipos sin GammaContext.
//
// Fuentes, en orden:
//   1. GEX Panel (AddOn, ventana propia). Tiene que estar ABIERTO (puede estar minimizado).
//      GexPanelWindow.MainTabControl → GexPanelTab._connectionManager._snapshot (+ _lock)
//        _callWallAll/Zero/One, _putWall…, _zeroGamma… : GexLevelValue { Value, HasEverBeenSet }
//      ViewModel._feedStatus ("Live"…), ViewModel._selectedInstrumentValue ("NQ", "ES"…)
//   2. Indicador GCIGexLevels puesto en el mismo gráfico.
//      _connectionManager._snapshot : _callWall, _putWall, _gammaFlip (+ _lock), _pendingStatus
// Mismo mapa que gammasmt (GsChalitoReaders.cs). Precios en escala del futuro (NQ/ES).
#region Using declarations
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using NinjaTrader.Gui.Chart;
using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.DirectWrite;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    public enum STCGexVencimiento { Todos, ZeroDTE, OneDTE }

    /// <summary>Foto inmutable de los niveles (NaN = sin dato).</summary>
    public sealed class STCGexFoto
    {
        public double Techo = double.NaN, Piso = double.NaN, Flip = double.NaN;
        public string Fuente = "", Estado = "", Error;
        public DateTime LeidoUtc;
        public bool Ok { get { return Error == null && (!double.IsNaN(Techo) || !double.IsNaN(Piso)); } }
    }

    public sealed class STCGexNiveles
    {
        private const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string PanelWindow = "NinjaTrader.NinjaScript.AddOns.GCIGexPanel.GPView.GexPanelWindow";
        private const string PanelTab    = "NinjaTrader.NinjaScript.AddOns.GCIGexPanel.GPView.GexPanelTab";
        private const string GciType     = "NinjaTrader.NinjaScript.Indicators.GammaContext.GCIGexLevels";

        private readonly string _simbolo;            // "NQ", "ES"… (MNQ→NQ, MES→ES)
        private readonly STCGexVencimiento _venc;
        private volatile List<object> _tabs = new List<object>();
        private volatile object _gci;
        private DateTime _ultBusquedaPanel = DateTime.MinValue, _ultBusquedaGci = DateTime.MinValue, _ultLectura = DateTime.MinValue;
        private volatile STCGexFoto _foto = new STCGexFoto { Error = "buscando GEX Panel…" };

        public STCGexNiveles(string instrumento, STCGexVencimiento venc)
        {
            string s = (instrumento ?? "").ToUpperInvariant();
            _simbolo = s == "MNQ" ? "NQ" : s == "MES" ? "ES" : s == "MYM" ? "YM" : s == "M2K" ? "RTY" : s;
            _venc = venc;
        }

        public STCGexFoto Foto { get { return _foto; } }

        /// <summary>Relee como mucho una vez por segundo. Se puede llamar desde cualquier hilo.</summary>
        public STCGexFoto Actualizar(ChartControl cc)
        {
            if ((DateTime.UtcNow - _ultLectura).TotalSeconds < 1) return _foto;
            _ultLectura = DateTime.UtcNow;
            try
            {
                BuscarPaneles();
                STCGexFoto f = null;
                string motivoPanel = null;
                foreach (object tab in _tabs)
                {
                    var p = LeerPanel(tab);
                    if (p == null) continue;
                    if (p.Ok) { f = p; break; }
                    motivoPanel = p.Error;
                }
                if (f == null)
                {
                    BuscarGci(cc);
                    if (_gci != null)
                    {
                        var g = LeerGci(_gci);
                        if (g.Ok) f = g; else if (motivoPanel == null) motivoPanel = g.Error;
                    }
                }
                _foto = f ?? new STCGexFoto
                {
                    Error = motivoPanel ?? (_tabs.Count == 0 ? "abre el GEX Panel de GammaContext (" + _simbolo + ")" : "GEX Panel sin " + _simbolo),
                    LeidoUtc = DateTime.UtcNow
                };
            }
            catch (Exception ex) { _foto = new STCGexFoto { Error = ex.GetType().Name, LeidoUtc = DateTime.UtcNow }; }
            return _foto;
        }

        // ── GEX Panel ───────────────────────────────────────────────────────
        private void BuscarPaneles()
        {
            if ((DateTime.UtcNow - _ultBusquedaPanel).TotalSeconds < 10) return;
            _ultBusquedaPanel = DateTime.UtcNow;
            System.Windows.Window[] wins;
            try
            {
                var all = NinjaTrader.Core.Globals.AllWindows;
                lock (all) { wins = new System.Windows.Window[all.Count]; all.CopyTo(wins, 0); }
            }
            catch { return; }

            var found = new List<object>();
            int pendientes = 0;
            foreach (var w in wins)
            {
                if (w == null || w.GetType().FullName != PanelWindow) continue;
                pendientes++;
                var win = w;
                win.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var pi = win.GetType().GetProperty("MainTabControl", F);
                        var tc = pi != null ? pi.GetValue(win, null) as System.Windows.Controls.TabControl : null;
                        if (tc != null)
                            foreach (object it in tc.Items)
                            {
                                object c = it is System.Windows.Controls.ContentControl ? ((System.Windows.Controls.ContentControl)it).Content : it;
                                if (c != null && c.GetType().FullName == PanelTab) lock (found) found.Add(c);
                            }
                    }
                    catch { }
                    if (System.Threading.Interlocked.Decrement(ref pendientes) == 0) _tabs = found;
                });
            }
            if (pendientes == 0) _tabs = found;
        }

        private STCGexFoto LeerPanel(object tab)
        {
            object vm = Prop(tab, "ViewModel");
            string inst = vm != null ? Convert.ToString(Campo(vm, "_selectedInstrumentValue"), CultureInfo.InvariantCulture) : null;
            if (!string.IsNullOrEmpty(inst) && !string.Equals(inst, _simbolo, StringComparison.OrdinalIgnoreCase)) return null;   // otro instrumento
            string st = vm != null ? Convert.ToString(Campo(vm, "_feedStatus"), CultureInfo.InvariantCulture) : null;

            var r = new STCGexFoto { Fuente = "GEX Panel", Estado = st ?? "", LeidoUtc = DateTime.UtcNow };
            if (st != null && st != "Live") { r.Error = "GEX Panel: feed " + st; return r; }
            object mgr = Campo(tab, "_connectionManager");
            object snap = mgr != null ? Campo(mgr, "_snapshot") : null;
            if (snap == null) { r.Error = "GEX Panel sin datos todavía"; return r; }

            string[] sufijos = _venc == STCGexVencimiento.ZeroDTE ? new[] { "Zero" }
                             : _venc == STCGexVencimiento.OneDTE ? new[] { "One" } : new[] { "All", "Zero" };   // All y, si no hay, 0DTE
            Action leer = () =>
            {
                foreach (string x in sufijos)
                {
                    if (double.IsNaN(r.Techo)) r.Techo = Nivel(snap, "_callWall" + x);
                    if (double.IsNaN(r.Piso))  r.Piso  = Nivel(snap, "_putWall" + x);
                    if (double.IsNaN(r.Flip))  r.Flip  = Nivel(snap, "_zeroGamma" + x);
                }
            };
            object lk = Campo(snap, "_lock");
            if (lk != null) lock (lk) { leer(); } else leer();
            if (double.IsNaN(r.Techo) && double.IsNaN(r.Piso)) r.Error = "GEX Panel: niveles sin valor";
            return r;
        }

        // ── GCIGexLevels en el gráfico ──────────────────────────────────────
        private void BuscarGci(ChartControl cc)
        {
            var actual = _gci as NinjaScriptBase;
            if (actual != null && actual.State == State.Terminated) _gci = null;
            if (_gci != null || cc == null || (DateTime.UtcNow - _ultBusquedaGci).TotalSeconds < 10) return;
            _ultBusquedaGci = DateTime.UtcNow;
            cc.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    foreach (object ind in cc.Indicators)
                        if (ind != null && ind.GetType().FullName == GciType) { _gci = ind; break; }
                }
                catch { }
            });
        }

        private STCGexFoto LeerGci(object gci)
        {
            var r = new STCGexFoto { Fuente = "GCIGexLevels", LeidoUtc = DateTime.UtcNow };
            string st = Convert.ToString(Campo(gci, "_pendingStatus"), CultureInfo.InvariantCulture);
            r.Estado = st ?? "";
            if (st != null && st != "Live") { r.Error = "GCIGexLevels: feed " + st; return r; }
            object mgr = Campo(gci, "_connectionManager");
            object snap = mgr != null ? Campo(mgr, "_snapshot") : null;
            if (snap == null) { r.Error = "GCIGexLevels sin datos todavía"; return r; }
            Action leer = () =>
            {
                r.Techo = Nivel(snap, "_callWall");
                r.Piso  = Nivel(snap, "_putWall");
                r.Flip  = Nivel(snap, "_gammaFlip");
            };
            object lk = Campo(snap, "_lock");
            if (lk != null) lock (lk) { leer(); } else leer();
            if (double.IsNaN(r.Techo) && double.IsNaN(r.Piso)) r.Error = "GCIGexLevels: niveles sin valor";
            return r;
        }

        // ── Reflexión ───────────────────────────────────────────────────────
        private static object Campo(object o, string nombre)
        {
            if (o == null) return null;
            for (Type t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                FieldInfo f = t.GetField(nombre, F | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(o);
            }
            return null;
        }

        private static object Prop(object o, string nombre)
        {
            if (o == null) return null;
            PropertyInfo p = o.GetType().GetProperty(nombre, F);
            return p != null ? p.GetValue(o, null) : null;
        }

        // GexLevelValue { Value, HasEverBeenSet } → NaN si nunca llegó o no es un precio válido
        private static double Nivel(object snap, string campo)
        {
            object v = Campo(snap, campo);
            if (v == null) return double.NaN;
            try
            {
                if (!Convert.ToBoolean(Prop(v, "HasEverBeenSet"))) return double.NaN;
                double d = Convert.ToDouble(Prop(v, "Value"), CultureInfo.InvariantCulture);
                return d > 0 ? d : double.NaN;
            }
            catch { return double.NaN; }
        }
        // ── Dibujo (SharpDX, desde OnRender del host) ───────────────────────
        /// <summary>
        /// Líneas de Techo/Piso/Flip a lo ancho del panel y, junto a la vela actual, un conector
        /// vertical desde el cierre hasta cada nivel con la distancia en puntos. Si el nivel está
        /// fuera de la vista, la etiqueta queda pegada al borde con ▲/▼.
        /// </summary>
        public static void Dibujar(RenderTarget rt, ChartControl cc, ChartScale cs, ChartPanel panel,
                                   STCGexFoto f, double precio, float xVela, bool lineas, bool flip)
        {
            if (rt == null || f == null || !f.Ok || double.IsNaN(precio) || precio <= 0) return;
            float top = panel.Y, bot = panel.Y + panel.H, izq = panel.X, der = panel.X + panel.W;
            float yPrecio = cs.GetYByValue(precio);
            float xc = Math.Min(Math.Max(xVela + 14f, izq + 4f), der - 175f);   // columna del conector

            using (var fmt = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                            SharpDX.DirectWrite.FontWeight.SemiBold, SharpDX.DirectWrite.FontStyle.Normal, 11.5f))
            using (var bTecho = new SolidColorBrush(rt, new Color4(0.94f, 0.33f, 0.31f, 1f)))
            using (var bPiso  = new SolidColorBrush(rt, new Color4(0.30f, 0.80f, 0.45f, 1f)))
            using (var bFlip  = new SolidColorBrush(rt, new Color4(0.95f, 0.77f, 0.25f, 1f)))
            using (var bFondo = new SolidColorBrush(rt, new Color4(0.07f, 0.08f, 0.11f, 0.85f)))
            using (var bTexto = new SolidColorBrush(rt, new Color4(0.95f, 0.96f, 0.98f, 1f)))
            using (var guion  = new StrokeStyle(NinjaTrader.Core.Globals.D2DFactory,
                                    new StrokeStyleProperties { DashStyle = SharpDX.Direct2D1.DashStyle.Dash }))
            {
                var aa = rt.AntialiasMode;
                rt.AntialiasMode = AntialiasMode.PerPrimitive;
                Uno(rt, cs, fmt, "Techo", f.Techo, precio, yPrecio, xc, top, bot, izq, der, bTecho, bFondo, bTexto, guion, lineas, 0f);
                Uno(rt, cs, fmt, "Piso",  f.Piso,  precio, yPrecio, xc, top, bot, izq, der, bPiso,  bFondo, bTexto, guion, lineas, 0f);
                if (flip) Uno(rt, cs, fmt, "Flip", f.Flip, precio, yPrecio, xc, top, bot, izq, der, bFlip, bFondo, bTexto, guion, lineas, 9f);
                rt.AntialiasMode = aa;
            }
        }

        private static void Uno(RenderTarget rt, ChartScale cs, TextFormat fmt, string nombre, double nivel, double precio,
                                float yPrecio, float xc, float top, float bot, float izq, float der,
                                SolidColorBrush color, SolidColorBrush fondo, SolidColorBrush texto, StrokeStyle guion,
                                bool lineas, float desfaseX)
        {
            if (double.IsNaN(nivel)) return;
            float y = cs.GetYByValue(nivel);
            bool fuera = y < top || y > bot;
            float yc = Math.Min(Math.Max(y, top + 2f), bot - 2f);
            if (lineas && !fuera)
                rt.DrawLine(new Vector2(izq, y), new Vector2(der, y), color, 1.2f, guion);

            // conector desde el cierre de la vela actual hasta el nivel
            float x = xc + desfaseX;
            float y0 = Math.Min(Math.Max(yPrecio, top), bot);
            rt.DrawLine(new Vector2(x, y0), new Vector2(x, yc), color, 2f);
            rt.DrawLine(new Vector2(x - 4f, yc), new Vector2(x + 4f, yc), color, 2f);

            double dist = nivel - precio;
            string txt = string.Format(CultureInfo.InvariantCulture, "{0}{1} {2}{3:F2} pts  ({4:F2})",
                         fuera ? (y < top ? "▲ " : "▼ ") : "", nombre, dist >= 0 ? "+" : "−", Math.Abs(dist), nivel);
            using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, txt, fmt, 400, 20))
            {
                float w = lay.Metrics.Width + 10f, h = lay.Metrics.Height + 4f;
                float lx = Math.Min(x + 8f, der - w - 2f);
                float ly = Math.Min(Math.Max(yc - h / 2f, top + 1f), bot - h - 1f);
                var caja = new RoundedRectangle { Rect = new RectangleF(lx, ly, w, h), RadiusX = 3f, RadiusY = 3f };
                rt.FillRoundedRectangle(caja, fondo);
                rt.DrawRoundedRectangle(caja, color, 1f);
                rt.DrawTextLayout(new Vector2(lx + 5f, ly + 2f), lay, texto);
            }
        }
    }
}
