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
        public string Fuente = "", Estado = "", Error, Venc = "";
        public DateTime LeidoUtc, MensajeUtc;   // MensajeUtc = último mensaje del servidor (MinValue = desconocido)
        /// <summary>Segundos desde el último mensaje del servidor; NaN si no se sabe.</summary>
        public double Antiguedad { get { return MensajeUtc == DateTime.MinValue ? double.NaN : (DateTime.UtcNow - MensajeUtc).TotalSeconds; } }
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

        /// <summary>Recibe una línea cada vez que cambia algún nivel (el host la manda a Output).</summary>
        public Action<string> Log;
        private double _ultTecho = double.NaN, _ultPiso = double.NaN, _ultFlip = double.NaN;
        private string _ultVenc = "";
        private static bool Cambio3(double a, double b)
        {
            if (double.IsNaN(a) && double.IsNaN(b)) return false;
            if (double.IsNaN(a) || double.IsNaN(b)) return true;
            return Math.Abs(a - b) > 0.009;
        }

        /// <summary>Texto corto: "vencimiento Todos · GEX Panel" (con edad = "· hace 4 s").</summary>
        public static string Frescura(STCGexFoto f, bool conEdad = false)
        {
            double a = f.Antiguedad;
            string edad = !conEdad || double.IsNaN(a) ? "" : a < 90 ? $"  ·  hace {a:F0} s" : $"  ·  hace {a / 60:F0} min";
            return (f.Venc.Length > 0 ? "vencimiento " + f.Venc + "  ·  " : "") + f.Fuente + edad;
        }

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
                if (f != null && Log != null &&
                    (Cambio3(f.Techo, _ultTecho) || Cambio3(f.Piso, _ultPiso) || Cambio3(f.Flip, _ultFlip) || f.Venc != _ultVenc))
                {
                    _ultTecho = f.Techo; _ultPiso = f.Piso; _ultFlip = f.Flip; _ultVenc = f.Venc;
                    var c = CultureInfo.InvariantCulture;
                    Log(string.Format(c, "[STC-GEX] {0:HH:mm:ss} {1} {2} ({3}): Techo {4:F2}  Piso {5:F2}  Flip {6:F2}",
                        DateTime.Now, _simbolo, f.Venc, f.Fuente, f.Techo, f.Piso, f.Flip));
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
                // los tres niveles del MISMO vencimiento: el primero que tenga Techo o Piso
                foreach (string x in sufijos)
                {
                    double t = Nivel(snap, "_callWall" + x), p = Nivel(snap, "_putWall" + x);
                    if (double.IsNaN(t) && double.IsNaN(p)) continue;
                    r.Techo = t; r.Piso = p; r.Flip = Nivel(snap, "_zeroGamma" + x);
                    r.Venc  = x == "All" ? "Todos" : x == "Zero" ? "0DTE" : "1DTE";
                    break;
                }
                object lm = Campo(snap, "_lastMessageUtc");
                if (lm is DateTime) r.MensajeUtc = (DateTime)lm;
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
            var r = new STCGexFoto { Fuente = "GCIGexLevels", LeidoUtc = DateTime.UtcNow,
                                     Venc = Convert.ToString(Prop(gci, "Expiration"), CultureInfo.InvariantCulture) ?? "" };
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
                object lm = Campo(snap, "_lastMessageUtc");
                if (lm is DateTime) r.MensajeUtc = (DateTime)lm;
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
        // Cada etiqueta (Techo, Piso, Flip) se puede arrastrar con el mouse; el
        // desplazamiento respecto de su posición automática se guarda en Offsets
        // (texto "nombre:dx:dy;…", lo persiste el host). Doble clic = volver a la
        // posición automática. Las que no se movieron se separan solas si se encimán.
        private static readonly string[] Nombres = { "Techo", "Piso", "Flip" };
        private readonly Dictionary<string, Vector2> _off = new Dictionary<string, Vector2>();
        private readonly Dictionary<string, RectangleF> _rects = new Dictionary<string, RectangleF>();
        private string _arrastrando;
        private Vector2 _inicioRaton, _inicioOff;
        private ChartControl _cc;
        /// <summary>Se llama al soltar una etiqueta movida (o al reiniciarla) con el texto para guardar.</summary>
        public Action<string> Cambio;

        public string Offsets
        {
            get
            {
                var partes = new List<string>();
                foreach (var kv in _off)
                    partes.Add(kv.Key + ":" + kv.Value.X.ToString("F0", CultureInfo.InvariantCulture) + ":" + kv.Value.Y.ToString("F0", CultureInfo.InvariantCulture));
                return string.Join(";", partes);
            }
            set
            {
                _off.Clear();
                if (string.IsNullOrWhiteSpace(value)) return;
                foreach (string p in value.Split(';'))
                {
                    string[] a = p.Split(':');
                    float x, y;
                    if (a.Length == 3 && float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                                      && float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                        _off[a[0]] = new Vector2(x, y);
                }
            }
        }

        public void Conectar(ChartControl cc)
        {
            if (cc == null || _cc != null) return;
            _cc = cc;
            cc.PreviewMouseLeftButtonDown += AlPresionar;
            cc.PreviewMouseMove           += AlMover;
            cc.PreviewMouseLeftButtonUp   += AlSoltar;
        }

        public void Desconectar()
        {
            if (_cc == null) return;
            _cc.PreviewMouseLeftButtonDown -= AlPresionar;
            _cc.PreviewMouseMove           -= AlMover;
            _cc.PreviewMouseLeftButtonUp   -= AlSoltar;
            _cc = null;
        }

        private Vector2 Raton(System.Windows.Input.MouseEventArgs e)
        {
            var p = e.GetPosition(_cc as System.Windows.IInputElement);
            return new Vector2((float)ChartingExtensions.ConvertToHorizontalPixels(p.X, _cc.PresentationSource),
                               (float)ChartingExtensions.ConvertToVerticalPixels(p.Y, _cc.PresentationSource));
        }

        private string Golpe(Vector2 m)
        {
            lock (_rects)
                foreach (var kv in _rects)
                    if (kv.Value.Contains(m.X, m.Y)) return kv.Key;
            return null;
        }

        private void AlPresionar(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_cc == null) return;
            Vector2 m = Raton(e);
            string n = Golpe(m);
            if (n == null) return;
            if (e.ClickCount == 2)
            {
                _off.Remove(n);
                Cambio?.Invoke(Offsets);
                _cc.InvalidateVisual();
                e.Handled = true;
                return;
            }
            Vector2 o;
            _arrastrando = n;
            _inicioRaton = m;
            _inicioOff   = _off.TryGetValue(n, out o) ? o : Vector2.Zero;
            e.Handled    = true;   // que el chart no se desplace mientras se arrastra la etiqueta
        }

        private void AlMover(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_arrastrando == null || _cc == null) return;
            if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) { _arrastrando = null; return; }
            Vector2 m = Raton(e);
            _off[_arrastrando] = _inicioOff + (m - _inicioRaton);
            _cc.InvalidateVisual();
            e.Handled = true;
        }

        private void AlSoltar(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_arrastrando == null) return;
            _arrastrando = null;
            Cambio?.Invoke(Offsets);
            e.Handled = true;
        }

        private struct Etiqueta
        {
            public string Nombre, Texto;
            public float YNivel, YConector, W, H;
            public RectangleF Caja;
            public bool Fuera, Movida;
            public SolidColorBrush Color;
        }

        /// <summary>
        /// Líneas de Techo/Piso/Flip a lo ancho del panel y, junto a la vela actual, un conector
        /// vertical desde el cierre hasta cada nivel con la distancia en puntos. Si el nivel está
        /// fuera de la vista, la etiqueta queda en el borde con ▲/▼.
        /// </summary>
        public void Dibujar(RenderTarget rt, ChartControl cc, ChartScale cs, ChartPanel panel,
                            STCGexFoto f, double precio, float xVela, bool lineas, bool flip)
        {
            if (rt == null || f == null || !f.Ok || double.IsNaN(precio) || precio <= 0) return;
            float top = panel.Y, bot = panel.Y + panel.H, izq = panel.X, der = panel.X + panel.W;
            float yPrecio = Math.Min(Math.Max(cs.GetYByValue(precio), top), bot);
            float xc = Math.Min(Math.Max(xVela + 14f, izq + 4f), der - 190f);   // columna del conector

            using (var fmt = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                            SharpDX.DirectWrite.FontWeight.SemiBold, SharpDX.DirectWrite.FontStyle.Normal, 11.5f))
            using (var bTecho = new SolidColorBrush(rt, new Color4(0.94f, 0.33f, 0.31f, 1f)))
            using (var bPiso  = new SolidColorBrush(rt, new Color4(0.30f, 0.80f, 0.45f, 1f)))
            using (var bFlip  = new SolidColorBrush(rt, new Color4(0.95f, 0.77f, 0.25f, 1f)))
            using (var bFondo = new SolidColorBrush(rt, new Color4(0.07f, 0.08f, 0.11f, 0.88f)))
            using (var bTexto = new SolidColorBrush(rt, new Color4(0.95f, 0.96f, 0.98f, 1f)))
            using (var guion  = new StrokeStyle(NinjaTrader.Core.Globals.D2DFactory,
                                    new StrokeStyleProperties { DashStyle = SharpDX.Direct2D1.DashStyle.Dash }))
            {
                var aa = rt.AntialiasMode;
                rt.AntialiasMode = AntialiasMode.PerPrimitive;

                // 1. Etiquetas con su posición automática
                var ets = new List<Etiqueta>();
                double[] niveles = { f.Techo, f.Piso, f.Flip };
                SolidColorBrush[] colores = { bTecho, bPiso, bFlip };
                var c = CultureInfo.InvariantCulture;
                for (int k = 0; k < 3; k++)
                {
                    if (k == 2 && !flip) continue;
                    double nivel = niveles[k];
                    if (double.IsNaN(nivel)) continue;
                    float y = cs.GetYByValue(nivel);
                    bool fuera = y < top || y > bot;
                    double dist = nivel - precio;
                    string txt = string.Format(c, "{0}{1} {2}{3:F2} pts  ({4:F2})",
                                 fuera ? (y < top ? "▲ " : "▼ ") : "", Nombres[k], dist >= 0 ? "+" : "−", Math.Abs(dist), nivel);
                    float w, h;
                    using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, txt, fmt, 400, 20))
                    { w = lay.Metrics.Width + 10f; h = lay.Metrics.Height + 4f; }
                    float yc = Math.Min(Math.Max(y, top + 2f), bot - 2f);
                    Vector2 o;
                    bool movida = _off.TryGetValue(Nombres[k], out o);
                    float lx = Math.Min(xc + 8f, der - w - 2f) + (movida ? o.X : 0f);
                    float ly = yc - h / 2f + (movida ? o.Y : 0f);
                    ets.Add(new Etiqueta { Nombre = Nombres[k], Texto = txt, YNivel = y, YConector = yc, W = w, H = h,
                                           Caja = new RectangleF(lx, ly, w, h), Fuera = fuera, Movida = movida, Color = colores[k] });
                }

                // 2. Separar las automáticas que se encimán (de arriba hacia abajo y luego dentro del panel)
                var auto = ets.FindAll(x => !x.Movida);
                auto.Sort((a, b) => a.Caja.Y.CompareTo(b.Caja.Y));
                for (int k = 1; k < auto.Count; k++)
                {
                    var prev = auto[k - 1]; var cur = auto[k];
                    float minY = prev.Caja.Y + prev.H + 3f;
                    if (cur.Caja.Y < minY) { cur.Caja = new RectangleF(cur.Caja.X, minY, cur.W, cur.H); auto[k] = cur; }
                }
                for (int k = auto.Count - 1; k >= 0; k--)   // si la última se salió por abajo, subir el bloque
                {
                    var cur = auto[k];
                    float maxY = (k == auto.Count - 1 ? bot - 1f : auto[k + 1].Caja.Y - 3f) - cur.H;
                    if (cur.Caja.Y > maxY) { cur.Caja = new RectangleF(cur.Caja.X, maxY, cur.W, cur.H); auto[k] = cur; }
                }
                for (int k = 0; k < auto.Count; k++)
                {
                    var cur = auto[k];
                    if (cur.Caja.Y < top + 1f) { cur.Caja = new RectangleF(cur.Caja.X, top + 1f, cur.W, cur.H); auto[k] = cur; }
                }
                var finales = new List<Etiqueta>(auto);
                finales.AddRange(ets.FindAll(x => x.Movida));

                // 3. Dibujar líneas, conectores y cajas
                var nuevos = new Dictionary<string, RectangleF>();
                float dx = 0f;
                foreach (var e in finales)
                {
                    if (lineas && !e.Fuera)
                        rt.DrawLine(new Vector2(izq, e.YNivel), new Vector2(der, e.YNivel), e.Color, 1.2f, guion);
                    float x = xc + dx; dx += 5f;   // conectores un poco separados entre sí
                    rt.DrawLine(new Vector2(x, yPrecio), new Vector2(x, e.YConector), e.Color, 2f);
                    rt.DrawLine(new Vector2(x - 4f, e.YConector), new Vector2(x + 4f, e.YConector), e.Color, 2f);
                    // guía fina desde la punta del conector hasta la caja (si se movió o se separó)
                    float cy = e.Caja.Y + e.H / 2f;
                    if (Math.Abs(cy - e.YConector) > 2f || e.Movida)
                        rt.DrawLine(new Vector2(x + 4f, e.YConector), new Vector2(e.Caja.X, cy), e.Color, 1f, guion);

                    var caja = new RoundedRectangle { Rect = e.Caja, RadiusX = 3f, RadiusY = 3f };
                    rt.FillRoundedRectangle(caja, bFondo);
                    rt.DrawRoundedRectangle(caja, e.Color, e.Nombre == _arrastrando ? 2f : 1f);
                    using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, e.Texto, fmt, 400, 20))
                        rt.DrawTextLayout(new Vector2(e.Caja.X + 5f, e.Caja.Y + 2f), lay, bTexto);
                    nuevos[e.Nombre] = e.Caja;
                }
                // rótulo junto al precio: de dónde salen los niveles y hace cuánto llegó el último dato
                bool viejo = f.Antiguedad > 120;
                using (var fChico = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                                   SharpDX.DirectWrite.FontWeight.Normal, SharpDX.DirectWrite.FontStyle.Normal, 10f))
                using (var bGris = new SolidColorBrush(rt, viejo ? new Color4(1f, 0.74f, 0.2f, 1f) : new Color4(0.70f, 0.73f, 0.80f, 1f)))
                using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory,
                                                "GEX " + Frescura(f, true) + (viejo ? "  ⚠" : ""), fChico, 400, 16))
                {
                    float w = lay.Metrics.Width + 8f, h = lay.Metrics.Height + 2f;
                    float lx = Math.Min(xc + 22f, der - w - 2f), ly = Math.Min(Math.Max(yPrecio + 6f, top + 1f), bot - h - 1f);
                    rt.FillRectangle(new RectangleF(lx, ly, w, h), bFondo);
                    rt.DrawTextLayout(new Vector2(lx + 4f, ly + 1f), lay, bGris);
                }
                lock (_rects) { _rects.Clear(); foreach (var kv in nuevos) _rects[kv.Key] = kv.Value; }
                rt.AntialiasMode = aa;
            }
        }
    }
}
