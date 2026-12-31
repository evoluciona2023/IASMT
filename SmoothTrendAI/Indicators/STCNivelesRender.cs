// Niveles de una entrada (entrada, stop, TP1/TP2/TP3) dibujados como "caja de posición":
// zona roja entre entrada y stop, zona verde hasta el último objetivo, proyectadas a la
// derecha desde la vela de señal, con etiquetas pequeñas tipo píldora que no tachan la línea
// ni se encimán. Se dibuja en OnRender con SharpDX (no son objetos de dibujo de NT8).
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
            using (var bRojo     = new SolidColorBrush(rt, new Color4(0.94f, 0.33f, 0.31f, 1f)))
            using (var bVerde    = new SolidColorBrush(rt, new Color4(0.30f, 0.80f, 0.45f, 1f)))
            using (var bVerde2   = new SolidColorBrush(rt, new Color4(0.20f, 0.90f, 0.65f, 1f)))
            using (var bOro      = new SolidColorBrush(rt, new Color4(0.95f, 0.77f, 0.25f, 1f)))
            using (var bBlanco   = new SolidColorBrush(rt, new Color4(0.92f, 0.93f, 0.95f, 1f)))
            using (var bZonaRoja = new SolidColorBrush(rt, new Color4(0.94f, 0.33f, 0.31f, 0.16f)))
            using (var bZonaVer  = new SolidColorBrush(rt, new Color4(0.30f, 0.80f, 0.45f, 0.11f)))
            using (var bFondo    = new SolidColorBrush(rt, new Color4(0.07f, 0.08f, 0.11f, 0.88f)))
            using (var bTexto    = new SolidColorBrush(rt, new Color4(0.95f, 0.96f, 0.98f, 1f)))
            using (var guion     = new StrokeStyle(NinjaTrader.Core.Globals.D2DFactory,
                                       new StrokeStyleProperties { DashStyle = SharpDX.Direct2D1.DashStyle.Dash }))
            {
                var aa = rt.AntialiasMode;
                rt.AntialiasMode = AntialiasMode.PerPrimitive;
                for (int k = 0; k < lista.Length; k++)
                {
                    Nivel n = lista[k];
                    int fin = n.Barra + AnchoBarras;
                    if (k + 1 < lista.Length) fin = Math.Min(fin, lista[k + 1].Barra);   // no pisar la siguiente señal
                    if (fin < cb.FromIndex || n.Barra > cb.ToIndex) continue;           // fuera de la vista
                    float x0 = cc.GetXByBarIndex(cb, n.Barra);
                    float x1 = Math.Min(x0 + paso * Math.Max(3, fin - n.Barra), der - 2f);
                    if (x1 - x0 < 30f) x1 = Math.Min(x0 + 30f, der - 2f);
                    if (x1 <= izq) continue;

                    double tpFin = !double.IsNaN(n.Tp3) ? n.Tp3 : !double.IsNaN(n.Tp2) ? n.Tp2 : n.Tp1;
                    float yE = cs.GetYByValue(n.Entrada), yS = cs.GetYByValue(n.Stop), yT = cs.GetYByValue(tpFin);

                    // Zonas de riesgo y de objetivo
                    rt.FillRectangle(new RectangleF(x0, Math.Min(yE, yS), x1 - x0, Math.Abs(yS - yE)), bZonaRoja);
                    rt.FillRectangle(new RectangleF(x0, Math.Min(yE, yT), x1 - x0, Math.Abs(yT - yE)), bZonaVer);

                    double riesgoT = n.TickSize > 0 ? Math.Abs(n.Entrada - n.Stop) / n.TickSize : 0;
                    double riesgoPts = Math.Abs(n.Entrada - n.Stop);
                    var rot = new List<Rotulo>();
                    Action<double, SolidColorBrush, string, bool> linea = (precio, color, texto, discontinua) =>
                    {
                        if (double.IsNaN(precio)) return;
                        float y = cs.GetYByValue(precio);
                        if (discontinua) rt.DrawLine(new Vector2(x0, y), new Vector2(x1, y), color, 1.2f, guion);
                        else             rt.DrawLine(new Vector2(x0, y), new Vector2(x1, y), color, 1.6f);
                        rot.Add(new Rotulo { Texto = texto, Y = y, Color = color });
                    };
                    Func<double, string> rTxt = tp => riesgoPts > 0
                        ? (Math.Abs(tp - n.Entrada) / riesgoPts).ToString("0.#", inv) + "R" : "";

                    linea(n.Entrada, bBlanco, "Entrada " + n.Entrada.ToString("F2", inv), false);
                    linea(n.Stop, bRojo, string.Format(inv, "Stop {0:F2}  ·  −{1:F1} pts  ·  ${2:F0}",
                                                         n.Stop, riesgoPts, riesgoT * n.ValTick), false);
                    linea(n.Tp1, bVerde,  string.Format(inv, "TP1 {0:F2}  ·  {1}", n.Tp1, rTxt(n.Tp1)), true);
                    linea(n.Tp2, bVerde2, string.Format(inv, "TP2 {0:F2}  ·  {1}", n.Tp2, rTxt(n.Tp2)), true);
                    linea(n.Tp3, bOro,    string.Format(inv, "TP3 {0:F2}  ·  {1}", n.Tp3, rTxt(n.Tp3)), true);

                    // Píldoras a la derecha de la caja, centradas en su línea y sin encimarse
                    for (int i = 0; i < rot.Count; i++)
                    {
                        var r = rot[i];
                        using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, r.Texto, fmt, 400, 18))
                        {
                            float w = lay.Metrics.Width + 10f, h = lay.Metrics.Height + 3f;
                            float lx = Math.Min(x1 + 4f, der - w - 2f);
                            r.Caja = new RectangleF(lx, r.Y - h / 2f, w, h);
                        }
                        rot[i] = r;
                    }
                    rot.Sort((a, b) => a.Caja.Y.CompareTo(b.Caja.Y));
                    for (int i = 1; i < rot.Count; i++)
                    {
                        var p = rot[i - 1]; var c = rot[i];
                        float minY = p.Caja.Y + p.Caja.Height + 2f;
                        if (c.Caja.Y < minY) { c.Caja = new RectangleF(c.Caja.X, minY, c.Caja.Width, c.Caja.Height); rot[i] = c; }
                    }
                    foreach (var r in rot)
                    {
                        if (r.Caja.Bottom < top || r.Caja.Top > bot) continue;
                        float cy = r.Caja.Y + r.Caja.Height / 2f;
                        if (Math.Abs(cy - r.Y) > 1.5f)   // guía hasta su línea si se tuvo que correr
                            rt.DrawLine(new Vector2(x1, r.Y), new Vector2(r.Caja.X, cy), r.Color, 1f);
                        var caja = new RoundedRectangle { Rect = r.Caja, RadiusX = 3f, RadiusY = 3f };
                        rt.FillRoundedRectangle(caja, bFondo);
                        rt.DrawRoundedRectangle(caja, r.Color, 1f);
                        using (var lay = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, r.Texto, fmt, 400, 18))
                            rt.DrawTextLayout(new Vector2(r.Caja.X + 5f, r.Caja.Y + 1.5f), lay, bTexto);
                    }
                }
                rt.AntialiasMode = aa;
            }
        }
    }
}
