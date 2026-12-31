// Niveles de una entrada (entrada, stop, TP1/TP2/TP3) proyectados a la derecha desde la vela
// de señal hasta donde terminó la operación. Para no tapar las velas: sin rellenos, líneas
// finas y etiquetas compactas con precio (✓/✗ según se alcanzó); la ficha completa
// (precios, pts, $, R) solo mientras la operación de la última señal sigue abierta.
// Se dibuja en OnRender con SharpDX (no son objetos de dibujo de NT8).
#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using NinjaTrader.Gui.Chart;
using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.DirectWrite;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    public sealed class STCNivelesEntrada
    {
        private sealed class Nivel
        {
            public int    Barra;
            public bool   Largo;
            public double Entrada, Stop, Tp1, Tp2, Tp3, ValTick, TickSize;
        }

        private readonly List<Nivel> _lista = new List<Nivel>();
        private readonly object _lock = new object();

        /// <summary>Barras hacia la derecha que ocupa la caja (se corta en la siguiente señal).</summary>
        public int AnchoBarras = 14;

        public void Agregar(int barra, bool largo, double entrada, double stop, double tp1, double tp2, double tp3,
                            double valTick, double tickSize)
        {
            Func<double, double> rt = v => double.IsNaN(v) || tickSize <= 0 ? v : Math.Round(v / tickSize) * tickSize;
            entrada = rt(entrada); stop = rt(stop); tp1 = rt(tp1); tp2 = rt(tp2); tp3 = rt(tp3);
            lock (_lock)
            {
                _lista.RemoveAll(n => n.Barra == barra);
                _lista.Add(new Nivel { Barra = barra, Largo = largo, Entrada = entrada, Stop = stop, Tp1 = tp1,
                                       Tp2 = tp2, Tp3 = tp3, ValTick = valTick, TickSize = tickSize });
                _lista.Sort((a, b) => a.Barra.CompareTo(b.Barra));
            }
        }

        public void Quitar(int barra) { lock (_lock) _lista.RemoveAll(n => n.Barra == barra); }
        public void Limpiar()         { lock (_lock) _lista.Clear(); }

        private struct Rotulo { public string Texto; public float Y; public RectangleF Caja; public SolidColorBrush Color; }

        public void Dibujar(RenderTarget rt, ChartControl cc, ChartScale cs, ChartPanel panel, ChartBars cb)
        {
            if (rt == null || cc == null || cb == null) return;
            Nivel[] lista;
            lock (_lock) lista = _lista.ToArray();
            if (lista.Length == 0) return;

            float top = panel.Y, bot = panel.Y + panel.H, izq = panel.X, der = panel.X + panel.W;
            float paso = (float)Math.Max(2.0, cc.Properties.BarDistance);
            var inv = CultureInfo.InvariantCulture;

            using (var fmt = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                            SharpDX.DirectWrite.FontWeight.SemiBold, SharpDX.DirectWrite.FontStyle.Normal, 10.5f))
            using (var fmtCorto = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                            SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, 9f))
            using (var bRojo     = new SolidColorBrush(rt, new Color4(0.94f, 0.33f, 0.31f, 1f)))
            using (var bVerde    = new SolidColorBrush(rt, new Color4(0.30f, 0.80f, 0.45f, 1f)))
            using (var bVerde2   = new SolidColorBrush(rt, new Color4(0.20f, 0.90f, 0.65f, 1f)))
            using (var bOro      = new SolidColorBrush(rt, new Color4(0.95f, 0.77f, 0.25f, 1f)))
            using (var bBlanco   = new SolidColorBrush(rt, new Color4(0.92f, 0.93f, 0.95f, 1f)))
            using (var bRojoT    = new SolidColorBrush(rt, new Color4(0.94f, 0.33f, 0.31f, 0.90f)))
            using (var bVerdeT   = new SolidColorBrush(rt, new Color4(0.30f, 0.80f, 0.45f, 0.85f)))
            using (var bVerde2T  = new SolidColorBrush(rt, new Color4(0.20f, 0.90f, 0.65f, 0.85f)))
            using (var bOroT     = new SolidColorBrush(rt, new Color4(0.95f, 0.77f, 0.25f, 0.85f)))
            using (var bBlancoT  = new SolidColorBrush(rt, new Color4(0.92f, 0.93f, 0.95f, 0.85f)))
            using (var bGuia     = new SolidColorBrush(rt, new Color4(0.75f, 0.77f, 0.82f, 0.30f)))
            using (var bFondoC   = new SolidColorBrush(rt, new Color4(0.07f, 0.08f, 0.11f, 0.78f)))
            using (var bFondo    = new SolidColorBrush(rt, new Color4(0.07f, 0.08f, 0.11f, 0.88f)))
            using (var bTexto    = new SolidColorBrush(rt, new Color4(0.95f, 0.96f, 0.98f, 1f)))
            using (var guion     = new StrokeStyle(NinjaTrader.Core.Globals.D2DFactory,
                                       new StrokeStyleProperties { DashStyle = SharpDX.Direct2D1.DashStyle.Dash }))
            {
                var aa = rt.AntialiasMode;
                rt.AntialiasMode = AntialiasMode.PerPrimitive;
                int ultBarra = cb.Bars != null ? cb.Bars.Count - 1 : cb.ToIndex;
                for (int k = 0; k < lista.Length; k++)
                {
                    Nivel n = lista[k];
                    // ── Cómo terminó: se recorre desde la vela siguiente a la señal ──
                    // Si en una misma vela se tocan stop y objetivo, se asume el stop (conservador).
                    bool stopTocado = false, t1 = false, t2 = false, t3 = false, tpFinal = false;
                    int finOp = Math.Min(n.Barra + AnchoBarras, ultBarra);
                    for (int i = n.Barra + 1; i <= Math.Min(n.Barra + AnchoBarras, ultBarra); i++)
                    {
                        double hi = cb.Bars.GetHigh(i), lo = cb.Bars.GetLow(i);
                        double favor = n.Largo ? hi : lo, contra = n.Largo ? lo : hi;
                        Func<double, bool> llega = tp => !double.IsNaN(tp) && (n.Largo ? favor >= tp : favor <= tp);
                        if (n.Largo ? contra <= n.Stop : contra >= n.Stop) { stopTocado = true; finOp = i; break; }
                        t1 |= llega(n.Tp1); t2 |= llega(n.Tp2); t3 |= llega(n.Tp3);
                        double tpUlt = !double.IsNaN(n.Tp3) ? n.Tp3 : !double.IsNaN(n.Tp2) ? n.Tp2 : n.Tp1;
                        if (llega(tpUlt)) { finOp = i; tpFinal = true; break; }
                    }
                    int finCaja = Math.Max(finOp, n.Barra + 3);
                    // Una señal posterior que empieza antes de que esta termine la "tapa": queda tenue
                    bool tapada = k + 1 < lista.Length && lista[k + 1].Barra < finCaja;
                    int fin = tapada ? lista[k + 1].Barra : finCaja;
                    if (fin < cb.FromIndex || n.Barra > cb.ToIndex) continue;           // fuera de la vista
                    float x0 = cc.GetXByBarIndex(cb, n.Barra);
                    float x1 = Math.Min(x0 + Math.Max(paso * Math.Max(1, fin - n.Barra), tapada ? 0f : 45f), der - 2f);   // mínimo legible con barras comprimidas
                    if (x1 <= izq) continue;

                    double tpFin = !double.IsNaN(n.Tp3) ? n.Tp3 : !double.IsNaN(n.Tp2) ? n.Tp2 : n.Tp1;
                    float yE = cs.GetYByValue(n.Entrada), yS = cs.GetYByValue(n.Stop), yT = cs.GetYByValue(tpFin);

                    if (tapada)
                    {
                        // Solo líneas finas y tenues hasta la señal siguiente, sin zonas ni etiquetas
                        using (var bTenue = new SolidColorBrush(rt, new Color4(0.75f, 0.77f, 0.82f, 0.35f)))
                        {
                            rt.DrawLine(new Vector2(x0, yE), new Vector2(x1, yE), bTenue, 1f);
                            rt.DrawLine(new Vector2(x0, yS), new Vector2(x1, yS), bTenue, 1f, guion);
                            rt.DrawLine(new Vector2(x0, yT), new Vector2(x1, yT), bTenue, 1f, guion);
                        }
                        continue;
                    }

                    // Sin rellenos sobre las velas: solo líneas finas semitransparentes y una franja
                    // delgada al final de la caja (rojo = riesgo, verde = objetivo) para leer el R:R.

                    double riesgoT = n.TickSize > 0 ? Math.Abs(n.Entrada - n.Stop) / n.TickSize : 0;
                    double riesgoPts = Math.Abs(n.Entrada - n.Stop);
                    // La última señal, si a la derecha de la última vela hay espacio libre, lleva la
                    // ficha completa allí (no tapa velas). Las demás llevan una etiqueta corta.
                    bool abierta = !stopTocado && !tpFinal && n.Barra + AnchoBarras > ultBarra;
                    bool ultima = k == lista.Length - 1 && abierta;
                    var rot = new List<Rotulo>();
                    Action<double, SolidColorBrush, SolidColorBrush, string, string, bool> linea =
                        (precio, color, colorT, corto, largo, discontinua) =>
                    {
                        if (double.IsNaN(precio)) return;
                        float y = cs.GetYByValue(precio);
                        if (discontinua) rt.DrawLine(new Vector2(x0, y), new Vector2(x1, y), colorT, 1.2f, guion);
                        else             rt.DrawLine(new Vector2(x0, y), new Vector2(x1, y), colorT, 1.5f);
                        rot.Add(new Rotulo { Texto = ultima ? largo : corto, Y = y, Color = color });
                    };
                    Func<double, string> rTxt = tp => riesgoPts > 0
                        ? (Math.Abs(tp - n.Entrada) / riesgoPts).ToString("0.#", inv) + "R" : "";

                    linea(n.Entrada, bBlanco, bBlancoT, string.Format(inv, "{0} {1:F2}", n.Largo ? "▲" : "▼", n.Entrada),
                          string.Format(inv, "{0} {1:F2}", n.Largo ? "▲ Largo" : "▼ Corto", n.Entrada), false);
                    linea(n.Stop, bRojo, bRojoT, string.Format(inv, "{0}SL {1:F2}", stopTocado ? "✗ " : "", n.Stop),
                          string.Format(inv, "{0}Stop {1:F2} · −{2:F1} pts · ${3:F0}",
                                        stopTocado ? "✗ " : "", n.Stop, riesgoPts, riesgoT * n.ValTick), false);
                    linea(n.Tp1, bVerde,  bVerdeT,  string.Format(inv, "{0}TP1 {1:F2}", t1 ? "✓ " : "", n.Tp1),
                          string.Format(inv, "{0}TP1 {1:F2} · {2}", t1 ? "✓ " : "", n.Tp1, rTxt(n.Tp1)), true);
                    linea(n.Tp2, bVerde2, bVerde2T, string.Format(inv, "{0}TP2 {1:F2}", t2 ? "✓ " : "", n.Tp2),
                          string.Format(inv, "{0}TP2 {1:F2} · {2}", t2 ? "✓ " : "", n.Tp2, rTxt(n.Tp2)), true);
                    linea(n.Tp3, bOro,    bOroT,    string.Format(inv, "{0}TP3 {1:F2}", t3 ? "✓ " : "", n.Tp3),
                          string.Format(inv, "{0}TP3 {1:F2} · {2}", t3 ? "✓ " : "", n.Tp3, rTxt(n.Tp3)), true);

                    var f = ultima ? fmt : fmtCorto;
                    float wMax = 0f, hMax = 0f;
                    foreach (var r in rot)
                        using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, r.Texto, f, 400, 18))
                        { wMax = Math.Max(wMax, lay.Metrics.Width + (ultima ? 12f : 6f)); hMax = Math.Max(hMax, lay.Metrics.Height + (ultima ? 3f : 1f)); }
                    float lx = ultima ? Math.Min(x1 + 6f, der - wMax - 2f) : x1 + 3f;
                    for (int i = 0; i < rot.Count; i++)
                    {
                        var r = rot[i];
                        r.Caja = new RectangleF(lx, r.Y - hMax / 2f, wMax, hMax);
                        rot[i] = r;
                    }
                    rot.Sort((a, b) => a.Caja.Y.CompareTo(b.Caja.Y));
                    for (int i = 1; i < rot.Count; i++)
                    {
                        var p = rot[i - 1]; var c = rot[i];
                        float minY = p.Caja.Y + p.Caja.Height + 1f;
                        if (c.Caja.Y < minY) { c.Caja = new RectangleF(c.Caja.X, minY, c.Caja.Width, c.Caja.Height); rot[i] = c; }
                    }
                    foreach (var r in rot)
                    {
                        if (r.Caja.Bottom < top || r.Caja.Top > bot) continue;
                        float cy = r.Caja.Y + r.Caja.Height / 2f;
                        if (ultima)
                        {
                            // guía tenue desde el final de la caja hasta la ficha
                            rt.DrawLine(new Vector2(x1, r.Y), new Vector2(r.Caja.X, cy), r.Color == bBlanco ? bBlancoT : bGuia, 1f, guion);
                            var caja = new RoundedRectangle { Rect = r.Caja, RadiusX = 3f, RadiusY = 3f };
                            rt.FillRoundedRectangle(caja, bFondo);
                            rt.FillRectangle(new RectangleF(r.Caja.X, r.Caja.Y + 2f, 3f, r.Caja.Height - 4f), r.Color);
                            using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, r.Texto, f, 400, 18))
                                rt.DrawTextLayout(new Vector2(r.Caja.X + 7f, r.Caja.Y + 1.5f), lay, bTexto);
                        }
                        else
                        {
                            // etiqueta compacta: fondo oscuro pequeño para que se lea sobre cualquier vela
                            rt.FillRoundedRectangle(new RoundedRectangle { Rect = r.Caja, RadiusX = 2f, RadiusY = 2f }, bFondoC);
                            using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, r.Texto, f, 400, 18))
                                rt.DrawTextLayout(new Vector2(r.Caja.X + 3f, r.Caja.Y + 0.5f), lay, r.Color);
                        }
                    }
                }
                rt.AntialiasMode = aa;
            }
        }
    }
}
