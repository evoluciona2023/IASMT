// Panel de estado arrastrable, compartido por el indicador SmoothTrendCloud y la
// estrategia STCFollower. Se dibuja con SharpDX en OnRender (no es un objeto de
// dibujo), se mueve arrastrándolo con el mouse y se minimiza con doble clic en la
// cabecera. La posición la guarda el host en sus propiedades (workspace).
#region Using declarations
using System;
using System.Collections.Generic;
using System.Windows.Input;
using NinjaTrader.Gui.Chart;
using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.DirectWrite;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    public enum STCEstado { Info, Ok, Alerta, Bloqueo, Neutro }

    public sealed class STCPanel
    {
        public sealed class FilaDatos
        {
            public string    Etiqueta;
            public string    Valor;
            public STCEstado Estado;
            public bool      Separador;
        }

        private sealed class Contenido
        {
            public string     Titulo = "", Insignia = "";
            public STCEstado  EstadoInsignia = STCEstado.Neutro;
            public List<FilaDatos> Filas = new List<FilaDatos>();
        }

        // Contenido: se arma en el hilo de datos y se publica de una vez (cambio de referencia)
        private volatile Contenido _c = new Contenido();
        private Contenido _nuevo;

        public void Empezar(string titulo, string insignia, STCEstado estadoInsignia)
        {
            _nuevo = new Contenido { Titulo = titulo ?? "", Insignia = insignia ?? "", EstadoInsignia = estadoInsignia };
        }
        public void Fila(string etiqueta, string valor, STCEstado estado)
        {
            if (_nuevo != null) _nuevo.Filas.Add(new FilaDatos { Etiqueta = etiqueta ?? "", Valor = valor ?? "", Estado = estado });
        }
        public void Separador()
        {
            if (_nuevo != null) _nuevo.Filas.Add(new FilaDatos { Separador = true });
        }
        public void Publicar()
        {
            if (_nuevo != null) { _c = _nuevo; _nuevo = null; }
        }

        // ── Posición (píxeles de dispositivo, relativa a la esquina sup. izq. del panel del chart) ──
        // X < 0 → todavía sin colocar: se ubica en la esquina superior derecha.
        public float X = -1, Y = 30;
        public bool  Minimizado;
        /// <summary>Se llama al soltar el panel tras moverlo (o al minimizar), para guardar la posición.</summary>
        public Action<float, float, bool> Cambio;

        private RectangleF _rect;          // última área dibujada (coordenadas del ChartControl)
        private RectangleF _rectCabecera;
        private bool       _arrastrando;
        private Vector2    _agarre;
        private ChartControl _cc;
        private ChartPanel   _panel;

        // ── Mouse ──────────────────────────────────────────────────────────
        public void Conectar(ChartControl cc, ChartPanel panel)
        {
            if (cc == null || _cc != null) return;
            _cc = cc; _panel = panel;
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
            _cc = null; _panel = null;
        }

        private Vector2 Raton(MouseEventArgs e)
        {
            var p = e.GetPosition(_cc as System.Windows.IInputElement);
            return new Vector2((float)ChartingExtensions.ConvertToHorizontalPixels(p.X, _cc.PresentationSource),
                               (float)ChartingExtensions.ConvertToVerticalPixels(p.Y, _cc.PresentationSource));
        }

        private void AlPresionar(object sender, MouseButtonEventArgs e)
        {
            if (_cc == null || _rect.Width <= 0) return;
            Vector2 m = Raton(e);
            if (!_rect.Contains(m.X, m.Y)) return;

            if (e.ClickCount == 2 && _rectCabecera.Contains(m.X, m.Y))
            {
                Minimizado = !Minimizado;
                Cambio?.Invoke(X, Y, Minimizado);
                _cc.InvalidateVisual();
                e.Handled = true;
                return;
            }
            _arrastrando = true;
            _agarre      = new Vector2(m.X - _rect.X, m.Y - _rect.Y);
            e.Handled    = true;   // que el chart no se desplace mientras se arrastra el panel
        }

        private void AlMover(object sender, MouseEventArgs e)
        {
            if (!_arrastrando || _cc == null || _panel == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _arrastrando = false; return; }
            Vector2 m = Raton(e);
            X = m.X - _agarre.X - _panel.X;
            Y = m.Y - _agarre.Y - _panel.Y;
            _cc.InvalidateVisual();
            e.Handled = true;
        }

        private void AlSoltar(object sender, MouseButtonEventArgs e)
        {
            if (!_arrastrando) return;
            _arrastrando = false;
            Cambio?.Invoke(X, Y, Minimizado);
            e.Handled = true;
        }

        // ── Dibujo ─────────────────────────────────────────────────────────
        private static Color4 ColorDe(STCEstado e)
        {
            switch (e)
            {
                case STCEstado.Ok:      return new Color4(0.30f, 0.85f, 0.45f, 1f);
                case STCEstado.Alerta:  return new Color4(1.00f, 0.74f, 0.20f, 1f);
                case STCEstado.Bloqueo: return new Color4(0.96f, 0.36f, 0.36f, 1f);
                case STCEstado.Neutro:  return new Color4(0.55f, 0.58f, 0.64f, 1f);
                default:                return new Color4(0.40f, 0.68f, 1.00f, 1f);
            }
        }

        public void Render(RenderTarget rt, ChartControl cc, ChartPanel panel)
        {
            if (rt == null || panel == null) return;
            _panel = panel;
            Contenido c = _c;

            const float pad = 8f, gap = 10f, punto = 7f;
            using (var fTitulo = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                                SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, 12.5f))
            using (var fEtiq = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                              SharpDX.DirectWrite.FontWeight.SemiBold, SharpDX.DirectWrite.FontStyle.Normal, 11.5f))
            using (var fValor = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
                                               SharpDX.DirectWrite.FontWeight.Normal, SharpDX.DirectWrite.FontStyle.Normal, 11.5f))
            using (var bFondo   = new SolidColorBrush(rt, new Color4(0.07f, 0.08f, 0.11f, 0.88f)))
            using (var bCab     = new SolidColorBrush(rt, new Color4(0.13f, 0.15f, 0.20f, 0.95f)))
            using (var bBorde   = new SolidColorBrush(rt, new Color4(0.30f, 0.34f, 0.42f, 0.9f)))
            using (var bTexto   = new SolidColorBrush(rt, new Color4(0.93f, 0.94f, 0.96f, 1f)))
            using (var bEtiq    = new SolidColorBrush(rt, new Color4(0.62f, 0.66f, 0.74f, 1f)))
            using (var bSep     = new SolidColorBrush(rt, new Color4(0.30f, 0.34f, 0.42f, 0.6f)))
            using (var bInsig   = new SolidColorBrush(rt, ColorDe(c.EstadoInsignia)))
            {
                // Medidas
                var lTitulo = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, c.Titulo, fTitulo, 2000, 100);
                var lInsig  = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, c.Insignia, fEtiq, 2000, 100);
                float hCab  = Math.Max(lTitulo.Metrics.Height, lInsig.Metrics.Height) + pad;
                float wCab  = lTitulo.Metrics.Width + (c.Insignia.Length > 0 ? lInsig.Metrics.Width + 3 * pad : 0);

                var filas = new List<Tuple<FilaDatos, TextLayout, TextLayout>>();
                float wEtiq = 0, wVal = 0, hFila = 16;
                if (!Minimizado)
                    foreach (var f in c.Filas)
                    {
                        if (f.Separador) { filas.Add(Tuple.Create(f, (TextLayout)null, (TextLayout)null)); continue; }
                        var le = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, f.Etiqueta, fEtiq, 2000, 100);
                        var lv = new TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, f.Valor, fValor, 2000, 100);
                        wEtiq = Math.Max(wEtiq, le.Metrics.Width);
                        wVal  = Math.Max(wVal, lv.Metrics.Width);
                        hFila = Math.Max(hFila, Math.Max(le.Metrics.Height, lv.Metrics.Height) + 3);
                        filas.Add(Tuple.Create(f, le, lv));
                    }

                float ancho = Math.Max(wCab + 2 * pad, pad + punto + 6 + wEtiq + gap + wVal + pad);
                float alto  = hCab;
                foreach (var t in filas) alto += t.Item1.Separador ? 7 : hFila;
                if (filas.Count > 0) alto += pad;

                // Posición: esquina sup. derecha por defecto; siempre dentro del panel del chart
                if (X < 0) X = panel.W - ancho - 12;
                float x = panel.X + Math.Max(0, Math.Min(X, panel.W - ancho));
                float y = panel.Y + Math.Max(0, Math.Min(Y, panel.H - alto));
                _rect         = new RectangleF(x, y, ancho, alto);
                _rectCabecera = new RectangleF(x, y, ancho, hCab);

                // Fondo, cabecera y borde
                var r = new RoundedRectangle { Rect = new RectangleF(x, y, ancho, alto), RadiusX = 6, RadiusY = 6 };
                rt.FillRoundedRectangle(r, bFondo);
                rt.FillRoundedRectangle(new RoundedRectangle { Rect = new RectangleF(x, y, ancho, hCab), RadiusX = 6, RadiusY = 6 }, bCab);
                rt.DrawRoundedRectangle(r, bBorde, 1f);

                rt.DrawTextLayout(new Vector2(x + pad, y + pad / 2), lTitulo, bTexto);
                if (c.Insignia.Length > 0)
                {
                    float wi = lInsig.Metrics.Width + 2 * pad - 4, hi = lInsig.Metrics.Height + 2;
                    float xi = x + ancho - wi - pad / 2, yi = y + (hCab - hi) / 2;
                    using (var bInsFondo = new SolidColorBrush(rt, new Color4(ColorDe(c.EstadoInsignia).Red,
                                           ColorDe(c.EstadoInsignia).Green, ColorDe(c.EstadoInsignia).Blue, 0.22f)))
                        rt.FillRoundedRectangle(new RoundedRectangle { Rect = new RectangleF(xi, yi, wi, hi), RadiusX = 4, RadiusY = 4 }, bInsFondo);
                    rt.DrawTextLayout(new Vector2(xi + (wi - lInsig.Metrics.Width) / 2, yi + 1), lInsig, bInsig);
                }

                // Filas
                float yy = y + hCab + pad / 2;
                foreach (var t in filas)
                {
                    if (t.Item1.Separador)
                    {
                        rt.DrawLine(new Vector2(x + pad, yy + 3), new Vector2(x + ancho - pad, yy + 3), bSep, 1f);
                        yy += 7; continue;
                    }
                    using (var bEst = new SolidColorBrush(rt, ColorDe(t.Item1.Estado)))
                    {
                        rt.FillEllipse(new Ellipse(new Vector2(x + pad + punto / 2, yy + hFila / 2), punto / 2, punto / 2), bEst);
                        rt.DrawTextLayout(new Vector2(x + pad + punto + 6, yy), t.Item2, bEtiq);
                        rt.DrawTextLayout(new Vector2(x + pad + punto + 6 + wEtiq + gap, yy), t.Item3,
                                          t.Item1.Estado == STCEstado.Neutro ? (Brush)bEtiq : bTexto);
                    }
                    t.Item2.Dispose(); t.Item3.Dispose();
                    yy += hFila;
                }
                lTitulo.Dispose(); lInsig.Dispose();
            }
        }

        // Convierte los prefijos de texto usados en los tableros (✓ ✗ ⚠ ? — …) en estado + texto limpio
        public static STCEstado Prefijo(ref string s)
        {
            if (string.IsNullOrEmpty(s)) return STCEstado.Neutro;
            string t = s.TrimStart();
            STCEstado e = t.StartsWith("✓") ? STCEstado.Ok
                        : t.StartsWith("✗") ? STCEstado.Bloqueo
                        : t.StartsWith("⚠") ? STCEstado.Alerta
                        : t.StartsWith("?") ? STCEstado.Alerta
                        : t.StartsWith("—") || t.StartsWith("…") ? STCEstado.Neutro
                        : STCEstado.Info;
            if (e != STCEstado.Info) s = t.Substring(1).TrimStart();
            return e;
        }
    }
}
