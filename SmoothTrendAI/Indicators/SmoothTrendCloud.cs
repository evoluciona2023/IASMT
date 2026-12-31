#region Using declarations
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript.DrawingTools;
using Newtonsoft.Json.Linq;
using System.Xml.Serialization;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    // Converter que muestra "Claude" / "OpenAI" como dropdown en el panel de propiedades de NT8
    public class STCIAProviderConverter : System.ComponentModel.TypeConverter
    {
        public override bool GetStandardValuesSupported(
            System.ComponentModel.ITypeDescriptorContext ctx) => true;
        public override bool GetStandardValuesExclusive(
            System.ComponentModel.ITypeDescriptorContext ctx) => true;
        public override StandardValuesCollection GetStandardValues(
            System.ComponentModel.ITypeDescriptorContext ctx)
            => new StandardValuesCollection(new[] { "Claude", "OpenAI" });
    }

    /// <summary>
    /// SmoothTrendCloud — Indicador de nube de doble EMA independiente.
    /// TriggerLine    = EMA(Input, TriggerPeriod)
    /// SmoothTrendLine = EMA(TriggerLine, SmoothPeriod)  ← EMA de EMA
    ///
    /// El fondo de cada barra se pinta con el color de la nube activa
    /// (opacidad configurable). Para ver la nube llena entre las dos líneas,
    /// agregar el indicador en un panel separado (IsOverlay = false desde
    /// el panel de propiedades del chart). En el panel de precios, el color
    /// de fondo es el efecto visual disponible.
    ///
    /// Detecta señales:
    ///   Tipo 1 — Cruce (HasCrossUpSignal / HasCrossDownSignal)
    ///   Tipo 2 — Toque de nube sin cruce (TouchedCloudFromAbove / TouchedCloudFromBelow)
    /// </summary>
    public class SmoothTrendCloud : Indicator
    {
        private STCGexNiveles _gex;   // Techo/Piso de GammaContext (solo en el gráfico)
        private DateTime      _ultTablero = DateTime.MinValue;
        private STCGammaConf  _gammaConf;   // confirmación gamma de la última señal (viaja a la IA)
        // ─── Serie interna para EMA-de-EMA ────────────────────────────────
        private Series<double> _triggerSeries;
        private EMA            _emaOfTrigger;

        // ─── Estado de la nube ─────────────────────────────────────────────
        private int  _barsInCurrentColor;
        private bool _lastColorWasUp;

        // ─── Señales públicas ──────────────────────────────────────────────
        private bool _hasCrossUpSignal;
        private bool _hasCrossDownSignal;
        private bool _touchedCloudFromAbove;
        private bool _touchedCloudFromBelow;

        // ─── Brushes con alfa pre-calculados ──────────────────────────────
        private SolidColorBrush _upBrush;
        private SolidColorBrush _downBrush;

        // ─── Rastreo de segmentos de color para Draw.Region ───────────────
        private int        _segmentStartBar;
        private Queue<int> _oldSegmentBars;
        private const int  SEGMENT_LOOKBACK = 300;

        // ─── Historial de señales visibles (flechas + texto IA + niveles + ✗) ─
        // Cada señal se registra como un paquete de tags con su día de sesión.
        // Se conservan las MaxSignalesVisibles más recientes (también de días anteriores).
        // Con SoloSenalesDelDia, al llegar una señal de una sesión nueva se borran las del día anterior.
        private readonly Queue<KeyValuePair<DateTime, List<string>>> _signalHistory =
            new Queue<KeyValuePair<DateTime, List<string>>>();
        // Decisiones de la IA ya registradas: al recargar se redibujan tal como fueron
        private Dictionary<string, STCIA.Decision> _iaHist = new Dictionary<string, STCIA.Decision>();
        private SimpleFont _fuenteRech;
        private readonly STCNivelesEntrada _niveles = new STCNivelesEntrada();   // cajas de entrada/stop/TP

        // ─── Validación IA ─────────────────────────────────────────────────
        private bool   _isRealtime;
        private string _lastAIDecision = "—";
        private string _lastSignalTime = "—";
        // Cola thread-safe: las acciones de dibujo del callback async se encolan
        // aquí y se ejecutan en el próximo OnBarUpdate (contexto NT8 correcto).
        private readonly ConcurrentQueue<Action> _pendingDraws = new ConcurrentQueue<Action>();

        // ─── Confluencia M15 ───────────────────────────────────────────────
        private bool _m15CloudIsUp;
        private int  _idxM15 = -1;

        // ─── Log de señales rechazadas ─────────────────────────────────────
        private string _rejectedLogPath;
        private static readonly object _logLock = new object();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ─── VWAP intradiario ─────────────────────────────────────────────
        private double   _vwapNumer;
        private double   _vwapDenom;
        private DateTime _vwapDate    = DateTime.MinValue;
        private double   _currentVWAP;

        // ─── Niveles de sesión (para la IA): día anterior y sesión actual ──
        private double _sesHigh = double.NaN, _sesLow = double.NaN, _sesClose = double.NaN;
        private double   _rthOpen = double.NaN;      // apertura de las 9:30
        private DateTime _rthDate = DateTime.MinValue;
        private double _prevHigh = double.NaN, _prevLow = double.NaN, _prevClose = double.NaN;

        // ─── Contador de señales por sesión ───────────────────────────────
        private int      _senalesHoy;
        private DateTime _fechaContador = DateTime.MinValue;

        // ─── Filtro de régimen (rango vs tendencia) ───────────────────────
        private ADX  _adxTrend;
        private bool _isTrending;

        // ─── Panel de estado arrastrable ───────────────────────────────────
        private STCPanel _panel;

        // ─── Filtro de condiciones de mercado (rango / volatilidad / extensión)
        private STCMarketFilter _mktFilter;

        // ─── BigFlow (GammaContext v1.5, opcional): niveles de operaciones grandes
        private NinjaTrader.NinjaScript.Strategies.STCBigFlowLink _bf;
        private string _bfResumen = "";

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description  = "Nube de doble EMA — SmoothTrendCloud. Señales Tipo 1 (cruce) y Tipo 2 (toque sin cruce).";
                Name         = "SmoothTrendCloud";
                Calculate    = Calculate.OnBarClose;
                IsOverlay    = true;
                DisplayInDataBox = true;
                ScaleJustification = NinjaTrader.Gui.Chart.ScaleJustification.Right;
                IsSuspendedWhileInactive = false;

                TriggerPeriod           = 12;
                SmoothPeriod            = 12;
                RegionOpacity           = 10;
                UpTrendColor            = Brushes.Cyan;
                DownTrendColor          = Brushes.Orange;
                ShowSignalArrows        = true;
                MinTrendBarsForPullback = 8;
                ShowType2Arrows         = true;
                EnableAIValidation      = false;
                AIProvider              = "Claude";
                AIApiKey                = "";
                AIMinConfidence         = 0.60;
                AIShowOnError           = true;
                EnableAlerts            = true;
                ShowDashboard           = true;
                DashboardX              = -1;      // -1 = esquina superior derecha
                DashboardY              = 30;
                DashboardMinimized      = false;
                UseM15Confluence        = false;
                ShowEntryLevels         = true;
                LevelStopBufferTicks    = 3;
                LevelTP1Ratio           = 2.0;
                LevelTP2Ratio           = 4.0;
                // 2026-12-29: pintar los mismos niveles que STCFollower (sus valores por defecto)
                NivelesComoEstrategia   = true;
                EstStopBufferTicks      = 6;
                EstStopATRMult          = 1.5;
                EstMinStopTicks         = 20;
                EstStopNubeMult         = 1.5;
                EstTP1Ratio             = 1.0;
                EstTP2Ratio             = 2.0;
                EstTP3Ratio             = 3.0;
                UseTimeFilter           = false;
                LogRejectedSignals      = true;
                MaxSignalesVisibles     = 3;
                SoloSenalesDelDia       = false;
                MarcarRechazadas        = true;
                ShowVWAP                = true;
                TickValue               = 2.0;
                VWAPSessionResetHour    = 18;
                ShowTrendRegime         = true;
                ADXPeriod               = 14;
                ADXMinTrend             = 15;
                UseMarketFilter         = true;
                MktMaxExtensionATR      = 1.0;
                UseDayDirection         = true;    // 2026-12-28: no dibujar señales contra el día
                DayDirectionATR         = 0.5;
                UseBigFlowFilter        = true;
                BigFlowBlockRoom        = false;   // 2026-12-28: solo informa (marca BF✓, dashboard, IA)
                BigFlowRoomRisk         = 1.0;
                BigFlowConsistentBidAsk = false;
                BigFlowMinVolume        = 50;
                BigFlowAggWindowMs      = 300;
                BigFlowExtremeBars      = 20;
                BigFlowExtremeTolTicks  = 4;
                BigFlowLicenseKey       = "";
                BigFlowRequireFavor     = false;
                BigFlowFavorATR         = 0.5;
                ShowGexLevels           = true;    // 2026-12-29: Techo/Piso de GammaContext con distancia a la vela actual
                GexExpiracion          = STCGexVencimiento.IgualQueElPanel;   // los mismos números que se ven en el panel
                GexDrawLines            = true;
                GexShowFlip             = true;
                GexLabelOffsets         = "";
                GexMarkSignals          = true;    // Γ✓/Γ✗ junto a la flecha + registro, para validar
                GexBlockSignals         = false;
                GexFlipPts              = 50;
                GexEspacioPts           = 50;
                GexBloquearPared        = true;    // 2026-12-31: sin señal si el Techo/Piso está a menos de N × stop
                GexParedMinR            = 1.0;     // 1 stop = ni siquiera hay espacio hasta TP1

                // Plot 0: TriggerLine (EMA rápida)
                AddPlot(new Stroke(Brushes.DodgerBlue, 2), PlotStyle.Line, "TriggerLine");
                // Plot 1: SmoothTrendLine (EMA de EMA)
                AddPlot(new Stroke(Brushes.Gold, 2),       PlotStyle.Line, "SmoothTrendLine");
                // Plot 2: VWAP intradiario
                AddPlot(new Stroke(Brushes.Yellow, DashStyleHelper.Dash, 1), PlotStyle.Line, "VWAP");
            }
            else if (State == State.Configure)
            {
                _triggerSeries = new Series<double>(this);
                if (UseM15Confluence)
                {
                    AddDataSeries(BarsPeriodType.Minute, 15);
                    _idxM15 = 1;
                }
            }
            else if (State == State.DataLoaded)
            {
                _emaOfTrigger       = EMA(_triggerSeries, SmoothPeriod);
                _adxTrend           = ADX(ADXPeriod);
                _mktFilter          = new STCMarketFilter
                {
                    // Validación 2026-12-10: rango y volatilidad no mejoraron resultados
                    // en MNQ → solo se filtra por precio alejado de la nube.
                    UseChop         = false,
                    UseFlips        = false,
                    UseVolSpike     = false,
                    MaxExtensionATR = MktMaxExtensionATR
                };
                // BigFlow solo cuando el indicador dibuja flechas en un chart.
                // Hospedado en una estrategia (STCFollower) no se crea: la estrategia
                // ya carga su propio GCIBigFlow y aquí sería una segunda instancia.
                _bf = null;
                _bfResumen = "";
                if (UseBigFlowFilter && (ShowSignalArrows || ShowType2Arrows)
                    && !(Parent is NinjaTrader.NinjaScript.Strategies.Strategy))
                {
                    _bf = new NinjaTrader.NinjaScript.Strategies.STCBigFlowLink();
                    if (_bf.Crear(this, BigFlowLicenseKey, BigFlowConsistentBidAsk,
                                  BigFlowMinVolume, BigFlowAggWindowMs, BigFlowExtremeBars, BigFlowExtremeTolTicks))
                    {
                        _bfResumen = "activo";
                        if (Bars != null && !Bars.IsTickReplay)
                            Print("[STC] BigFlow: Tick Replay desactivado — en barras históricas no habrá datos " +
                                  "(las flechas pasadas no se filtran por BigFlow).");
                    }
                    else
                    {
                        _bfResumen = "no disponible: " + _bf.Error;
                        Print($"[STC] BigFlow no disponible: {_bf.Error} — el indicador sigue sin este filtro.");
                        _bf = null;
                    }
                }

                _barsInCurrentColor = 0;
                _lastColorWasUp     = true;
                _segmentStartBar    = 0;
                _oldSegmentBars     = new Queue<int>();
                _signalHistory.Clear();
                _niveles.Limpiar();
                _fuenteRech         = new SimpleFont("Arial", 10);
                _iaHist             = new Dictionary<string, STCIA.Decision>();
                if (EnableAIValidation)
                    foreach (string suf in new[] { "_v2.csv", "_v3.csv" })   // _v2 = antes de la columna gamma
                        foreach (var kv in STCIA.LeerDecisiones("STC_IA_", suf, 7))
                            _iaHist[kv.Key] = kv.Value;
                _isRealtime         = false;
                _vwapNumer          = 0;
                _vwapDenom          = 0;
                _vwapDate           = DateTime.MinValue;
                _rthDate            = DateTime.MinValue;
                _rthOpen            = double.NaN;
                _sesHigh = _sesLow = _sesClose = double.NaN;
                _prevHigh = _prevLow = _prevClose = double.NaN;
                _currentVWAP        = 0;
                _senalesHoy         = 0;
                _fechaContador      = DateTime.MinValue;
                RebuildBrushes();

                if (LogRejectedSignals)
                {
                    _rejectedLogPath = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "NinjaTrader 8",
                        $"STC_rechazadas_{DateTime.Today:yyyyMMdd}.csv");
                    if (!System.IO.File.Exists(_rejectedLogPath))
                        System.IO.File.WriteAllText(_rejectedLogPath,
                            "Timestamp,Instrumento,Direccion,Tipo,Razon," +
                            "BarrasEnColor,NubeTicks,RSI,Sesion,Detalle\n");
                }
            }
            else if (State == State.Historical)
            {
                if (ShowDashboard && ChartControl != null && !(Parent is NinjaTrader.NinjaScript.StrategyBase))
                {
                    _panel = new STCPanel { X = (float)DashboardX, Y = (float)DashboardY, Minimizado = DashboardMinimized };
                    _panel.Cambio = (x, y, min) => { DashboardX = x; DashboardY = y; DashboardMinimized = min; };
                    RemoveDrawObject("STC_Dashboard");
                    ChartControl.Dispatcher.InvokeAsync(() => _panel?.Conectar(ChartControl, ChartPanel));
                }
                if (ShowGexLevels && ChartControl != null && !(Parent is NinjaTrader.NinjaScript.StrategyBase))
                {
                    _gex = new STCGexNiveles(Instrument?.MasterInstrument?.Name, GexExpiracion) { Offsets = GexLabelOffsets };
                    _gex.Cambio = o => GexLabelOffsets = o;
                    _gex.Log = linea => Print(linea);
                    var g = _gex;
                    ChartControl.Dispatcher.InvokeAsync(() => g.Conectar(ChartControl));
                }
            }
            else if (State == State.Realtime)
            {
                _isRealtime = true;
            }
            else if (State == State.Terminated)
            {
                if (_panel != null && ChartControl != null)
                {
                    var pnl = _panel;
                    ChartControl.Dispatcher.InvokeAsync(() => pnl.Desconectar());
                }
                _panel = null;
                if (_gex != null && ChartControl != null)
                {
                    var g = _gex;
                    ChartControl.Dispatcher.InvokeAsync(() => g.Desconectar());
                }
                _gex = null;
            }
        }

        // Dibuja las líneas (base) y encima el panel de estado
        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            base.OnRender(chartControl, chartScale);
            // Tablero en vivo cada 2 s (con OnBarClose solo se redibujaba al cerrar cada barra)
            if (ShowDashboard && _panel != null && _isRealtime && (DateTime.UtcNow - _ultTablero).TotalSeconds >= 2)
            {
                _ultTablero = DateTime.UtcNow;
                TriggerCustomEvent(o => { if (CurrentBar >= 0) ActualizarDashboard(); }, null);
            }
            // Cajas de entrada/stop/TP (debajo de las etiquetas GEX y del tablero)
            if (ShowEntryLevels)
                try { _niveles.Dibujar(RenderTarget, chartControl, chartScale, ChartPanel, ChartBars); } catch { }
            if (_gex != null)
            {
                try
                {
                    STCGexFoto f = _gex.Actualizar(chartControl);
                    int ult = Bars.Count - 1;
                    if (ult >= 0 && f.Ok)
                        _gex.Dibujar(RenderTarget, chartControl, chartScale, ChartPanel, f, Bars.GetClose(ult),
                                              chartControl.GetXByBarIndex(ChartBars, ult), GexDrawLines, GexShowFlip);
                }
                catch { }
            }
            if (ShowDashboard && _panel != null)
                _panel.Render(RenderTarget, chartControl, ChartPanel);
        }

        protected override void OnBarUpdate()
        {
            // ── Manejo de la serie M15 (confluencia multi-timeframe) ──────────
            if (BarsInProgress == _idxM15)
            {
                if (CurrentBars[_idxM15] >= 20)
                    _m15CloudIsUp = Closes[_idxM15][0] > EMA(BarsArray[_idxM15], 20)[0];
                return;
            }

            // Ignorar cualquier serie secundaria adicional (ej. Daily o M15 que
            // la estrategia embebedora haya registrado con AddDataSeries).
            // Sin este guard, esas barras resetean las señales del cloud y
            // corrompen HasCrossUpSignal / TouchedCloudFromAbove, etc.
            if (BarsInProgress != 0) return;

            // Ejecutar acciones de dibujo pendientes del callback async de IA.
            // Cada lambda coloca objetos en barras históricas (bAgo > 0), por eso
            // es necesario ForceRefresh() para que NT8 repinte esas posiciones.
            DrenarPendientes();

            if (CurrentBar < Math.Max(TriggerPeriod, SmoothPeriod) + 1)
                return;

            // ── Régimen de mercado (rango vs tendencia, vía ADX) ──────────
            _isTrending = CurrentBar >= ADXPeriod && _adxTrend[0] >= ADXMinTrend;

            // ── Reset contador diario ─────────────────────────────────────
            if (Time[0].Date != _fechaContador)
            {
                _senalesHoy    = 0;
                _fechaContador = Time[0].Date;
            }

            // ── VWAP intradiario — reset en inicio de sesión Globex ──────
            // La sesión Globex de CME arranca a las VWAPSessionResetHour (18:00 ET).
            // Barras antes de esa hora pertenecen a la sesión del día anterior.
            DateTime sesionFecha = Time[0].TimeOfDay.TotalHours >= VWAPSessionResetHour
                ? Time[0].Date
                : Time[0].Date.AddDays(-1);
            if (sesionFecha != _vwapDate)
            {
                _vwapNumer = 0;
                _vwapDenom = 0;
                _vwapDate  = sesionFecha;
                if (!double.IsNaN(_sesHigh))
                {
                    _prevHigh = _sesHigh; _prevLow = _sesLow; _prevClose = _sesClose;
                }
                _sesHigh = _sesLow = _sesClose = double.NaN;
            }
            _sesHigh  = double.IsNaN(_sesHigh) ? High[0] : Math.Max(_sesHigh, High[0]);
            _sesLow   = double.IsNaN(_sesLow)  ? Low[0]  : Math.Min(_sesLow,  Low[0]);
            _sesClose = Close[0];
            if (Time[0].Date != _rthDate && Time[0].TimeOfDay >= new TimeSpan(9, 30, 0))
            {
                _rthOpen = Open[0];
                _rthDate = Time[0].Date;
            }
            double tp = (High[0] + Low[0] + Close[0]) / 3.0;
            _vwapNumer  += tp * Volume[0];
            _vwapDenom  += Volume[0];
            _currentVWAP = _vwapDenom > 0 ? _vwapNumer / _vwapDenom : Close[0];
            if (ShowVWAP)
                Values[2][0] = _currentVWAP;
            else
                PlotBrushes[2][0] = Brushes.Transparent;

            // ── Calcular TriggerLine (primer EMA) ─────────────────────────
            double triggerVal = EMA(Input, TriggerPeriod)[0];
            _triggerSeries[0] = triggerVal;

            // ── Calcular SmoothTrendLine (EMA del primer EMA) ─────────────
            double smoothVal = _emaOfTrigger[0];

            // ── Asignar plots ─────────────────────────────────────────────
            TriggerLine[0]     = triggerVal;
            SmoothTrendLine[0] = smoothVal;

            // ── Condiciones de mercado (rango / volatilidad / extensión) ──
            _mktFilter.Update(Time[0], High[0], Low[0], Close[0], triggerVal, smoothVal);

            // ── Color de la nube y conteo de barras consecutivas ──────────
            bool cloudIsUp = triggerVal > smoothVal;

            if (cloudIsUp != _lastColorWasUp)
            {
                // Cerrar el segmento anterior con Draw.Region permanente
                int prevLen = CurrentBar - _segmentStartBar;
                if (prevLen > 0)
                {
                    string prevTag = $"CS_{_segmentStartBar}";
                    Draw.Region(this, prevTag, prevLen, 1,
                                TriggerLine, SmoothTrendLine,
                                null, _lastColorWasUp ? UpTrendColor : DownTrendColor,
                                RegionOpacity);
                    _oldSegmentBars.Enqueue(_segmentStartBar);

                    // Eliminar segmentos más antiguos que SEGMENT_LOOKBACK barras
                    while (_oldSegmentBars.Count > 0 &&
                           CurrentBar - _oldSegmentBars.Peek() > SEGMENT_LOOKBACK)
                        RemoveDrawObject($"CS_{_oldSegmentBars.Dequeue()}");
                }
                _segmentStartBar    = CurrentBar;
                _barsInCurrentColor = 1;
                _lastColorWasUp     = cloudIsUp;
                RebuildBrushes();
            }
            else
            {
                _barsInCurrentColor++;
            }

            // ── Colorear el plot según la dirección ───────────────────────
            PlotBrushes[0][0] = cloudIsUp ? Brushes.DodgerBlue : Brushes.OrangeRed;
            PlotBrushes[1][0] = cloudIsUp ? Brushes.Cyan       : Brushes.Orange;

            // ── Fondo de barra (tinte de nube en el panel del chart) ──────
            BackBrushes[0] = cloudIsUp ? _upBrush : _downBrush;

            // ── Nube rellena entre las dos líneas (segmento actual) ───────
            int curLen = CurrentBar - _segmentStartBar;
            if (curLen >= 0)
                Draw.Region(this, "CS_Current", curLen, 0,
                            TriggerLine, SmoothTrendLine,
                            null, cloudIsUp ? UpTrendColor : DownTrendColor,
                            RegionOpacity);

            // ── Detección de cruces (Tipo 1) ──────────────────────────────
            _hasCrossUpSignal   = CrossAbove(TriggerLine, SmoothTrendLine, 1);
            _hasCrossDownSignal = CrossBelow(TriggerLine, SmoothTrendLine, 1);

            if (ShowSignalArrows)
            {
                bool horarioOkT1 = !UseTimeFilter || EsHorarioCalidad();
                if (_hasCrossUpSignal)
                {
                    if (!horarioOkT1)
                        LogRechazada("LONG", "TrendStart", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("LONG", "TrendStart"))
                        EmitirSenal("LONG", "TrendStart", CurrentBar, Low[0] - TickSize * 4);
                }
                if (_hasCrossDownSignal)
                {
                    if (!horarioOkT1)
                        LogRechazada("SHORT", "TrendStart", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("SHORT", "TrendStart"))
                        EmitirSenal("SHORT", "TrendStart", CurrentBar, High[0] + TickSize * 4);
                }
            }

            // ── Detección de toque de nube sin cruce (Tipo 2) ─────────────
            // Solo válido cuando la nube lleva al menos MinTrendBarsForPullback barras
            // en el mismo color (tendencia establecida, no ruido inicial).
            _touchedCloudFromAbove = false;
            _touchedCloudFromBelow = false;

            if (_barsInCurrentColor >= MinTrendBarsForPullback)
            {
                double cloudTop    = Math.Max(triggerVal, smoothVal);
                double cloudBottom = Math.Min(triggerVal, smoothVal);

                if (cloudIsUp)
                {
                    // Tendencia alcista: mecha baja toca la nube pero cierra
                    // por encima del límite inferior → rechazo sin cruce
                    _touchedCloudFromAbove =
                        Low[0]   <= cloudTop    &&
                        Close[0] > cloudBottom;
                }
                else
                {
                    // Tendencia bajista: mecha alta toca la nube pero cierra
                    // por debajo del límite superior
                    _touchedCloudFromBelow =
                        High[0]  >= cloudBottom &&
                        Close[0] < cloudTop;
                }
            }

            // ── Señales visuales Tipo 2 (CloudPullback para trading manual) ──
            if (ShowType2Arrows)
            {
                bool horarioOk = !UseTimeFilter || EsHorarioCalidad();
                if (_touchedCloudFromAbove)
                {
                    if (!horarioOk)
                        LogRechazada("LONG", "CloudPullback", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("LONG", "CloudPullback"))
                    {
                        bool m15Ok = _idxM15 < 0 || !UseM15Confluence || _m15CloudIsUp;
                        if (m15Ok)
                            EmitirSenal("LONG", "CloudPullback", CurrentBar, Low[0] - TickSize * 6);
                        else
                            LogRechazada("LONG", "CloudPullback", "M15",
                                         $"m15=bajista señal=LONG barras={_barsInCurrentColor}");
                    }
                }
                if (_touchedCloudFromBelow)
                {
                    if (!horarioOk)
                        LogRechazada("SHORT", "CloudPullback", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("SHORT", "CloudPullback"))
                    {
                        bool m15Ok = _idxM15 < 0 || !UseM15Confluence || !_m15CloudIsUp;
                        if (m15Ok)
                            EmitirSenal("SHORT", "CloudPullback", CurrentBar, High[0] + TickSize * 6);
                        else
                            LogRechazada("SHORT", "CloudPullback", "M15",
                                         $"m15=alcista señal=SHORT barras={_barsInCurrentColor}");
                    }
                }
            }

            // ── Dashboard de estado ──────────────────────────────────────────
            if (ShowDashboard) ActualizarDashboard();
        }

        // ─── Filtro de mercado: true = señal bloqueada (y registrada) ──────
        private bool MercadoBloquea(string direction, string setupType)
        {
            string razon;
            if (UseMarketFilter && _mktFilter != null && !_mktFilter.Permite(direction == "LONG", out razon))
            {
                LogRechazada(direction, setupType, razon.Split(' ')[0], razon);
                return true;
            }
            if (UseDayDirection && _rthDate == Time[0].Date && !double.IsNaN(_rthOpen))
            {
                double atrD   = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
                double avance = (direction == "LONG" ? 1 : -1) * (Close[0] - _rthOpen);
                if (avance <= DayDirectionATR * atrD)
                {
                    LogRechazada(direction, setupType, "DIA",
                                 "apertura9:30=" + _rthOpen.ToString("F2", Inv) + " avance=" + avance.ToString("F2", Inv) +
                                 " <= " + DayDirectionATR.ToString("F2", Inv) + "xATR");
                    return true;
                }
            }
            if (BigFlowBloquea(direction, setupType)) return true;
            return GammaBloquea(direction, setupType);
        }

        // ─── BigFlow: ¿hay un nivel de operaciones grandes antes del objetivo? ─
        // Espacio medido en múltiplos del riesgo (distancia al stop), igual que
        // STCFollower con TP1Ratio=1.0: 1.0 = el nivel debe estar a ≥ 1R.
        private bool BigFlowBloquea(string direction, string setupType)
        {
            if (_bf == null || !_bf.Ok) { _bfResumen = ""; return false; }
            _bf.Sincronizar();

            bool   isLong = direction == "LONG";
            double stopD  = DistanciaStop(isLong, setupType);
            double lvl    = _bf.NivelEnContra(isLong, Close[0]);

            // Confirmación: nivel BigFlow a favor dentro/cerca de la nube
            double top   = Math.Max(TriggerLine[0], SmoothTrendLine[0]);
            double bot   = Math.Min(TriggerLine[0], SmoothTrendLine[0]);
            double atrL  = _mktFilter != null && _mktFilter.AtrLong > 0 ? _mktFilter.AtrLong : ATR(14)[0];
            double fav   = _bf.NivelAFavor(isLong, Close[0], top, bot, atrL * BigFlowFavorATR);
            bool   favOk = !double.IsNaN(fav);
            string conf  = favOk ? "  BF✓ " + (isLong ? "sop=" : "res=") + fav.ToString("F2", Inv) : "  sin confirmación";

            if (!double.IsNaN(lvl) && stopD > 0)
            {
                double room  = Math.Abs(lvl - Close[0]);
                double ratio = room / stopD;
                _bfResumen = (isLong ? "res=" : "sop=") + lvl.ToString("F2", Inv) + " espacio=" +
                             room.ToString("F2", Inv) + " (" + ratio.ToString("F2", Inv) + "R)" + conf;
                if (BigFlowBlockRoom && ratio < BigFlowRoomRisk)
                {
                    LogRechazada(direction, setupType, "BIGFLOW",
                                 $"nivel={lvl:F2} espacio={room:F2} ({ratio:F2}R < {BigFlowRoomRisk:F2}R)");
                    return true;
                }
            }
            else
                _bfResumen = "sin nivel en contra" + conf;

            if (BigFlowRequireFavor && !favOk)
            {
                LogRechazada(direction, setupType, "BIGFLOW-CONF",
                             $"sin nivel a favor a <={BigFlowFavorATR:F2} ATR de la nube");
                return true;
            }
            if (favOk)
                Draw.Text(this, $"BFok_{CurrentBar}", "BF✓", 0,
                          isLong ? Low[0] - TickSize * 14 : High[0] + TickSize * 14, Brushes.Gold);
            return false;
        }

        // ─── GammaContext: las 4 preguntas del curso como confirmación ─────
        // Solo en tiempo real (el GEX Panel no tiene historial). Marca Γ✓ / Γ✗ junto a
        // la flecha, registra todo en STC_Gamma_Indicador_yyyyMMdd.csv y deja el
        // contexto listo para la IA. Bloquear está apagado por defecto (sin validar).
        private bool GammaBloquea(string direction, string setupType)
        {
            _gammaConf = null;
            if (_gex == null || !_isRealtime) return false;
            bool isLong = direction == "LONG";
            STCGexFoto foto = _gex.Actualizar(ChartControl);
            STCGammaConf c = STCGexNiveles.Evaluar(foto, isLong, Close[0], GexFlipPts, GexEspacioPts);
            _gammaConf = c;

            // Pared delante (Techo para largos, Piso para cortos) demasiado cerca: no hay recorrido.
            // Sin GammaContext no hay foto válida y no se bloquea nada.
            if (GexBloquearPared && foto != null && foto.Ok)
            {
                double pared = isLong ? foto.Techo : foto.Piso;
                double stopD = DistanciaStop(isLong, setupType);
                double room  = double.IsNaN(pared) ? double.NaN : (isLong ? pared - Close[0] : Close[0] - pared);
                // room < 0: el precio ya pasó la pared → no hay pared delante
                if (!double.IsNaN(room) && room >= 0 && stopD > 0 && room < GexParedMinR * stopD)
                {
                    STCGexNiveles.LogCsv($"STC_Gamma_Indicador_{DateTime.Today:yyyyMMdd}.csv", Time[0], Instrument?.FullName ?? "",
                                         direction, setupType, Close[0], stopD, c, true,
                                         (EnableAIValidation ? "ia" : "sin_ia") + "|bloq_pared");
                    LogRechazada(direction, setupType, isLong ? "TECHO" : "PISO",
                                 string.Format(CultureInfo.InvariantCulture, "{0}={1:F2} a {2:F1} pts ({3:F2}× stop) < {4:F1}",
                                               isLong ? "Techo" : "Piso", pared, room, room / stopD, GexParedMinR));
                    return true;
                }
            }
            bool bloquear = GexBlockSignals && c.Ok && c.Contra > 0;
            STCGexNiveles.LogCsv($"STC_Gamma_Indicador_{DateTime.Today:yyyyMMdd}.csv", Time[0], Instrument?.FullName ?? "",
                                 direction, setupType, Close[0], DistanciaStop(isLong, setupType), c, bloquear,
                                 EnableAIValidation ? "ia" : "sin_ia");
            if (bloquear)
            {
                LogRechazada(direction, setupType, "GAMMA", c.Resumen.Replace(',', ';'));
                return true;
            }
            if (GexMarkSignals && c.Ok)
                Draw.Text(this, $"GXok_{CurrentBar}", c.Marca, 0,
                          isLong ? Low[0] - TickSize * 22 : High[0] + TickSize * 22,
                          c.Contra == 0 ? Brushes.DeepSkyBlue : Brushes.OrangeRed);
            return false;
        }

        // Mismo stop que dibujan los niveles de entrada (TrendStart / CloudPullback).
        // Con "Niveles iguales a la estrategia" es la fórmula de STCFollower (STARiskManager):
        // TrendStart = ancho de nube × 1.5; CloudPullback = extremo de la vela ± 6 ticks;
        // nunca menos de 1.5 ATR(14) ni de 20 ticks.
        private double DistanciaStop(bool isLong, string setupType)
        {
            double atrP = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
            if (NivelesComoEstrategia)
            {
                double d = setupType == "TrendStart"
                    ? CloudWidth * EstStopNubeMult
                    : (isLong ? Close[0] - Low[0] : High[0] - Close[0]) + EstStopBufferTicks * TickSize;
                d = Math.Max(d, atrP * EstStopATRMult);
                return Math.Max(d, EstMinStopTicks * TickSize);
            }
            if (setupType == "TrendStart")
                return Math.Max(CloudWidth * 1.5, Math.Max(atrP * 1.3, 6 * TickSize));
            double distV = isLong
                ? Close[0] - (Low[0]  - LevelStopBufferTicks * TickSize)
                : (High[0] + LevelStopBufferTicks * TickSize) - Close[0];
            return Math.Max(distV, Math.Max(atrP * 1.3, 6 * TickSize));
        }

        // ─── Emisión de señal (TrendStart y CloudPullback) con IA opcional ─
        // Ambos setups pasan por aquí: sin IA (o en histórico) la flecha se
        // dibuja directa; con IA en tiempo real se consulta al modelo y la
        // flecha solo aparece si aprueba. Así la IA cubre TODAS las entradas.
        private void EmitirSenal(string direction, string setupType, int barNum, double price)
        {
            if (_isRealtime) _senalesHoy++;
            bool isLong = direction == "LONG";
            bool isT1   = setupType == "TrendStart";

            string arrowTag = isT1 ? (isLong ? $"CrUp_{barNum}" : $"CrDn_{barNum}")
                                   : (isLong ? $"T2_Up_{barNum}" : $"T2_Dn_{barNum}");
            string textTag  = isT1 ? $"T1_Txt_{barNum}"  : $"T2_Txt_{barNum}";
            string waitTag  = isT1 ? $"T1_Wait_{barNum}" : $"T2_Wait_{barNum}";
            bool   autoSc   = isT1;
            Brush  arrowBr  = isT1 ? (isLong ? Brushes.Lime : Brushes.Red)
                                   : (isLong ? Brushes.Lime : Brushes.Magenta);
            Brush  aiBr     = isT1 ? (isLong ? Brushes.Lime : Brushes.Red)
                                   : (isLong ? Brushes.SpringGreen : Brushes.DeepPink);
            Brush  alertBr  = isT1 ? (isLong ? Brushes.LimeGreen : Brushes.OrangeRed)
                                   : (isLong ? Brushes.LimeGreen : Brushes.DeepPink);
            string sound    = NinjaTrader.Core.Globals.InstallDir +
                              (isT1 ? (isLong ? @"\sounds\Alert2.wav" : @"\sounds\Alert3.wav")
                                    : @"\sounds\Alert1.wav");
            string setupTxt = isT1 ? "Cruce" : "CloudPullback";

            // Niveles: mismo stop para el dibujo, el filtro BigFlow y la IA
            double entryP = Close[0];
            double stopD  = DistanciaStop(isLong, setupType);
            double stopP  = isLong ? entryP - stopD : entryP + stopD;
            double tp1P   = isLong ? entryP + stopD * RatioTP1 : entryP - stopD * RatioTP1;
            double tp2P   = isLong ? entryP + stopD * RatioTP2 : entryP - stopD * RatioTP2;
            double tp3P   = RatioTP3 <= 0 ? double.NaN
                          : isLong ? entryP + stopD * RatioTP3 : entryP - stopD * RatioTP3;
            // También en barras históricas: al recargar, las entradas válidas conservan sus niveles
            bool   showLvls = ShowEntryLevels;
            if (_isRealtime) _lastSignalTime = Time[0].ToString("HH:mm");

            // Con IA, en barras históricas: redibujar lo que la IA decidió en vivo
            // (queda en STC_IA_yyyyMMdd_v3.csv); si no hay registro, flecha tenue "sin validar".
            if (EnableAIValidation && !string.IsNullOrEmpty(AIApiKey) && !_isRealtime)
            {
                double yTxt = price + (isLong ? -TickSize * 12 : TickSize * 12);
                string corto = isT1 ? "T1" : "T2";
                STCIA.Decision dec;
                if (STCIA.BuscarDecision(_iaHist, Time[0], Instrument?.FullName ?? "Unknown", setupType, direction, out dec)
                    && dec.Motivo != "IA no disponible")
                {
                    if (dec.Aprobada)
                    {
                        if (isLong) Draw.ArrowUp(this,   arrowTag, autoSc, 0, price, aiBr);
                        else        Draw.ArrowDown(this, arrowTag, autoSc, 0, price, aiBr);
                        Draw.Text(this, textTag, $"IA {dec.Conf * 100:F0}%\n{STCIA.Corto(dec.Motivo, 40)}", 0, yTxt, aiBr);
                        var hTags = new List<string> { arrowTag, textTag };
                        if (showLvls)
                            hTags.AddRange(DibujarNiveles(isLong, barNum, entryP, stopP, tp1P, tp2P, tp3P));
                        RegisterSignal(hTags);
                    }
                    else
                    {
                        Draw.Text(this, textTag, false, $"✗ IA {dec.Conf * 100:F0}%  {STCIA.Corto(dec.Motivo, 40)}",
                                  0, yTxt, 0, Brushes.Gray, _fuenteRech, System.Windows.TextAlignment.Center,
                                  Brushes.Transparent, Brushes.Transparent, 0);
                        RegisterSignal(new List<string> { textTag });
                    }
                }
                else
                {
                    if (isLong) Draw.ArrowUp(this,   arrowTag, autoSc, 0, price, Brushes.DimGray);
                    else        Draw.ArrowDown(this, arrowTag, autoSc, 0, price, Brushes.DimGray);
                    Draw.Text(this, textTag, false, $"{corto} sin validar", 0, yTxt, 0, Brushes.DimGray, _fuenteRech,
                              System.Windows.TextAlignment.Center, Brushes.Transparent, Brushes.Transparent, 0);
                    RegisterSignal(new List<string> { arrowTag, textTag });
                }
                return;
            }

            if (!EnableAIValidation || string.IsNullOrEmpty(AIApiKey) || !_isRealtime)
            {
                // Sin IA: flecha directa
                if (isLong) Draw.ArrowUp(this,   arrowTag, autoSc, 0, price, arrowBr);
                else        Draw.ArrowDown(this, arrowTag, autoSc, 0, price, arrowBr);

                var tags = new List<string> { arrowTag };
                if (showLvls)
                    tags.AddRange(DibujarNiveles(isLong, barNum, entryP, stopP, tp1P, tp2P, tp3P));
                RegisterSignal(tags);

                if (EnableAlerts && _isRealtime)
                    Alert($"STC_{setupType}_{direction}_{barNum}", Priority.High,
                          $"SmoothTrendCloud — {setupTxt} {direction} {Instrument.FullName}",
                          sound, 30, alertBr, Brushes.Black);
                return;
            }

            _lastAIDecision = "consultando...";

            // Con IA en tiempo real: marcador de espera mientras llega respuesta
            Draw.Dot(this, waitTag, false, 0, price, Brushes.Gray);

            // Capturar datos de la barra actual (Task.Run corre en hilo aparte)
            var d = new STCIA.Datos
            {
                Direction   = direction,
                Setup       = setupType,
                Instrument  = Instrument?.FullName ?? "Unknown",
                Open        = Open[0],
                Close       = entryP,
                High        = High[0],
                Low         = Low[0],
                Trigger     = TriggerLine[0],
                Smooth      = SmoothTrendLine[0],
                CloudTicks  = TickSize > 0 ? CloudWidth / TickSize : 0,
                BarsInColor = _barsInCurrentColor,
                Rsi         = CurrentBar >= 20 ? RSI(Input, 14, 3)[0] : 50.0,
                AtrTicks    = CurrentBar >= 20 && TickSize > 0 ? ATR(14)[0] / TickSize : 10.0,
                ExtAtr      = _mktFilter != null ? _mktFilter.ExtensionATR(isLong) : 0,
                Adx         = AdxValue,
                VwapTicks   = TickSize > 0 && _currentVWAP > 0 ? (Close[0] - _currentVWAP) / TickSize : 0,
                StopTicks   = TickSize > 0 ? stopD / TickSize : 0,
                Tp1R        = RatioTP1,
                BigFlow     = UseBigFlowFilter ? _bfResumen : "",
                Gamma       = _gammaConf != null && _gammaConf.Ok ? _gammaConf.Json() : null,
                GammaMarca  = _gammaConf != null ? _gammaConf.Resumen : "",
                Hora        = Time[0].TimeOfDay,
                PrevHigh    = _prevHigh,
                PrevLow     = _prevLow,
                PrevClose   = _prevClose,
                SesHigh     = _sesHigh,
                SesLow      = _sesLow,
                Speed       = _mktFilter != null ? _mktFilter.SpeedRatio : double.NaN,
                MinConf     = AIMinConfidence,
                Velas       = STCIA.VelasRecientes(Open, High, Low, Close, CurrentBar, TickSize, 8),
                TickSz      = TickSize,
            };
            double smaVol = SMA(Volume, 20)[0];
            d.VolRatio    = smaVol > 0 ? Volume[0] / smaVol : 1.0;

            double minConf = AIMinConfidence;
            string prov    = AIProvider;
            string apiKey  = AIApiKey;
            double tickSz  = TickSize;
            bool   alerts  = EnableAlerts;
            bool   failOpen = AIShowOnError;
            bool   logRej  = LogRejectedSignals;
            string logPath = _rejectedLogPath;
            string tsLog   = Time[0].ToString("yyyy-MM-dd HH:mm:ss");
            string sesLog  = STCIA.SesionNY(d.Hora);

            Task.Run(async () =>
            {
                bool   approved = false;
                double conf     = 0;
                string reason   = "";
                bool   iaError  = false;
                try
                {
                    (approved, conf, reason) = await STCIA.ValidarAsync(d, minConf, prov, apiKey)
                                                     .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    reason  = "IA no disponible";
                    iaError = true;
                    NinjaTrader.Code.Output.Process(
                        $"[SmoothTrendCloud IA] {ex.Message}",
                        NinjaTrader.NinjaScript.PrintTo.OutputTab1);
                }

                // Encolar el dibujo para el próximo OnBarUpdate (contexto NT8 correcto).
                // barsAgo se calcula en el momento de ejecución para ubicar el objeto
                // en la barra de señal aunque hayan cerrado barras durante la espera.
                bool   approvedCap = approved;
                double confCap     = conf;
                string reasonCap   = reason;
                bool   errorCap    = iaError;
                _pendingDraws.Enqueue(() =>
                {
                    int bAgo = Math.Max(0, CurrentBar - barNum);
                    RemoveDrawObject(waitTag);
                    STCIA.LogDecision($"STC_IA_{DateTime.Today:yyyyMMdd}_v3.csv", tsLog, d, approvedCap, confCap, reasonCap, sesLog);
                    double txtY = price + (isLong ? -tickSz * 12 : tickSz * 12);
                    string corto = isT1 ? "T1" : "T2";

                    if (errorCap && failOpen)
                    {
                        // La IA falló (timeout, red, clave, saturación): no perder la señal.
                        _lastAIDecision = $"? {corto} {direction} IA no disponible";
                        if (isLong) Draw.ArrowUp(this,   arrowTag, autoSc, bAgo, price, arrowBr);
                        else        Draw.ArrowDown(this, arrowTag, autoSc, bAgo, price, arrowBr);
                        Draw.Text(this, textTag, "IA no disponible\nseñal sin validar", bAgo, txtY, Brushes.Gold);
                        var fTags = new List<string> { arrowTag, textTag };
                        if (showLvls)
                            fTags.AddRange(DibujarNiveles(isLong, barNum, entryP, stopP, tp1P, tp2P, tp3P, bAgo));
                        RegisterSignal(fTags);
                        if (alerts)
                            Alert($"STC_AIERR_{setupType}_{direction}_{barNum}", Priority.High,
                                  $"{setupTxt} {direction} — IA no disponible, señal SIN validar",
                                  sound, 30, alertBr, Brushes.Black);
                    }
                    else if (approvedCap)
                    {
                        _lastAIDecision = $"✓ {corto} {direction} {confCap * 100:F0}%";
                        if (isLong) Draw.ArrowUp(this,   arrowTag, autoSc, bAgo, price, aiBr);
                        else        Draw.ArrowDown(this, arrowTag, autoSc, bAgo, price, aiBr);

                        Draw.Text(this, textTag, $"IA {confCap * 100:F0}%\n{reasonCap}",
                                  bAgo, txtY, aiBr);

                        var aiTags = new List<string> { arrowTag, textTag };
                        if (showLvls)
                            aiTags.AddRange(DibujarNiveles(isLong, barNum, entryP, stopP, tp1P, tp2P, tp3P, bAgo));
                        RegisterSignal(aiTags);

                        if (alerts)
                            Alert($"STC_AI_{setupType}_{direction}_{barNum}", Priority.High,
                                  $"IA aprueba — {setupTxt} {direction} {confCap * 100:F0}%",
                                  sound, 30, alertBr, Brushes.Black);
                    }
                    else
                    {
                        _lastAIDecision = $"✗ {corto} {direction} {confCap * 100:F0}%  {reasonCap}  ({Time[bAgo]:HH:mm})";
                        Draw.Text(this, textTag, false, $"✗ IA {confCap * 100:F0}%  {STCIA.Corto(reasonCap, 40)}",
                                  bAgo, txtY, 0, Brushes.Gray, _fuenteRech, System.Windows.TextAlignment.Center,
                                  Brushes.Transparent, Brushes.Transparent, 0);
                        RegisterSignal(new List<string> { textTag });

                        if (logRej && !string.IsNullOrEmpty(logPath))
                        {
                            string line =
                                $"{tsLog},{d.Instrument},{direction},{setupType},IA," +
                                $"{d.BarsInColor},{d.CloudTicks.ToString("F1", Inv)},{d.Rsi.ToString("F1", Inv)},{sesLog}," +
                                $"\"conf={(confCap * 100).ToString("F0", Inv)}% {reasonCap.Replace("\"", "'").Replace("\r", "").Replace("\n", " ")}\"\n";
                            lock (_logLock)
                                try { System.IO.File.AppendAllText(logPath, line); } catch { }
                        }
                    }
                });
                // Dibujar ya, sin esperar al cierre de la próxima barra
                try { TriggerCustomEvent(o => DrenarPendientes(), null); } catch { }
            });
        }

        // Ejecuta los dibujos que dejó la consulta IA (siempre en el contexto de NT8:
        // desde OnBarUpdate o desde TriggerCustomEvent). Cada lambda coloca objetos en
        // barras ya pasadas (bAgo > 0), por eso ForceRefresh() para repintar.
        private void DrenarPendientes()
        {
            bool hubo = false;
            Action pendiente;
            while (_pendingDraws.TryDequeue(out pendiente))
            {
                try   { pendiente?.Invoke(); }
                catch (Exception ex)
                {
                    NinjaTrader.Code.Output.Process(
                        $"[STC] Error draw pendiente: {ex.Message}",
                        NinjaTrader.NinjaScript.PrintTo.OutputTab1);
                }
                hubo = true;
            }
            if (hubo)
            {
                if (ShowDashboard && _panel != null && CurrentBar >= 0) ActualizarDashboard();
                ForceRefresh();
            }
        }


        private string DiaResumen()
        {
            if (_rthDate != Time[0].Date || double.IsNaN(_rthOpen)) return "esperando apertura 9:30";
            double atrD = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
            double dif  = Close[0] - _rthOpen, marg = DayDirectionATR * atrD;
            string lado = dif > marg ? "solo LARGOS" : dif < -marg ? "solo CORTOS" : "ninguna";
            return $"apertura {_rthOpen:F2} ({(dif >= 0 ? "+" : "")}{dif:F2}) → {lado}";
        }

        // ─── Dashboard de estado en el chart ──────────────────────────────
        private void ActualizarDashboard()
        {
            if (_panel == null) return;
            if (State == State.Historical && CurrentBar < Bars.Count - 2) return;   // solo lo reciente
            bool alcista = _lastColorWasUp;
            string inst  = Instrument?.MasterInstrument?.Name ?? "";
            _panel.Empezar($"SmoothTrendCloud  ·  {inst}", alcista ? "▲ ALCISTA" : "▼ BAJISTA",
                           alcista ? STCEstado.Ok : STCEstado.Bloqueo);

            string m15 = _idxM15 >= 0 && UseM15Confluence ? $"   ·   M15 {(_m15CloudIsUp ? "▲" : "▼")}" : "";
            _panel.Fila("Nube", $"{(alcista ? "Alcista" : "Bajista")}  ·  {_barsInCurrentColor} barras{m15}",
                        alcista ? STCEstado.Ok : STCEstado.Bloqueo);

            if (UseDayDirection)
            {
                string dia = DiaResumen();
                _panel.Fila("Día", dia, dia.Contains("solo") ? STCEstado.Ok
                                     : dia.Contains("ninguna") ? STCEstado.Alerta : STCEstado.Neutro);
            }
            if (ShowTrendRegime)
                _panel.Fila("Régimen", $"{(_isTrending ? "Tendencia" : "Rango")}  ·  ADX {AdxValue:F1}",
                            _isTrending ? STCEstado.Info : STCEstado.Neutro);
            if (UseMarketFilter && _mktFilter != null)
            {
                bool ext = _mktFilter.IsExtended(alcista);
                _panel.Fila("Mercado", _mktFilter.Resumen(), ext ? STCEstado.Alerta : STCEstado.Ok);
            }
            if (_currentVWAP > 0)
                _panel.Fila("VWAP", $"{_currentVWAP:F2}  ·  precio {(Close[0] > _currentVWAP ? "arriba" : "abajo")}", STCEstado.Info);
            if (_gex != null && !_isRealtime)
                _panel.Fila("Gamma", "se activa en tiempo real (el GEX Panel no tiene historial)", STCEstado.Neutro);
            else if (_gex != null)
            {
                STCGexFoto g = _gex.Actualizar(ChartControl);
                if (g.Ok)
                {
                    double pr = Bars.GetClose(Bars.Count - 1);   // último precio (el tablero se refresca cada 2 s)
                    Func<double, string> d = v => double.IsNaN(v) ? "—" : (v - pr >= 0 ? "+" : "−") + Math.Abs(v - pr).ToString("F1", CultureInfo.InvariantCulture);
                    double dT = double.IsNaN(g.Techo) ? double.MaxValue : Math.Abs(g.Techo - pr);
                    double dP = double.IsNaN(g.Piso)  ? double.MaxValue : Math.Abs(g.Piso - pr);
                    bool cerca = Math.Min(dT, dP) <= 20.0;   // < 20 pts de una pared: zona de reacción (curso)
                    bool viejo = g.Antiguedad > 120;
                    _panel.Fila("Gamma", $"Techo {d(g.Techo)}  ·  Piso {d(g.Piso)}" + (GexShowFlip ? $"  ·  Flip {d(g.Flip)}" : "") + " pts",
                                cerca || viejo ? STCEstado.Alerta : STCEstado.Info);
                    _panel.Fila("", STCGexNiveles.Frescura(g) + (viejo ? "  ·  ⚠ sin datos nuevos" : ""), viejo ? STCEstado.Alerta : STCEstado.Neutro);
                    if (GexMarkSignals)
                    {
                        STCGammaConf cf = STCGexNiveles.Evaluar(g, alcista, pr, GexFlipPts, GexEspacioPts);
                        _panel.Fila(alcista ? "Γ largo" : "Γ corto", cf.Resumen,
                                    !cf.Ok ? STCEstado.Neutro : cf.Contra == 0 ? STCEstado.Ok : STCEstado.Bloqueo);
                    }
                }
                else
                    _panel.Fila("Gamma", g.Error ?? "sin datos", STCEstado.Neutro);
            }
            if (UseBigFlowFilter)
                _panel.Fila("BigFlow", _bfResumen.Length > 0 ? _bfResumen : "sin datos",
                            _bfResumen.Contains("BF✓") ? STCEstado.Ok : STCEstado.Neutro);

            _panel.Separador();
            _panel.Fila("Señal", $"{_lastSignalTime}   ·   hoy {_senalesHoy}", _senalesHoy > 0 ? STCEstado.Info : STCEstado.Neutro);
            if (EnableAIValidation)
            {
                string ia = _lastAIDecision;
                if (string.IsNullOrWhiteSpace(AIApiKey))
                    ia = "✗  encendida, pero falta la API Key";
                else if (ia == "—" || string.IsNullOrWhiteSpace(ia))   // todavía sin consultas: antes salía vacío
                    ia = $"✓  encendida ({AIProvider}, ≥{AIMinConfidence * 100:F0}%) · esperando señal" + (_isRealtime ? "" : " en tiempo real");
                STCEstado e = STCPanel.Prefijo(ref ia);
                _panel.Fila("IA", ia, e == STCEstado.Info ? STCEstado.Neutro : e);
            }
            else
                _panel.Fila("IA", "apagada", STCEstado.Neutro);
            _panel.Fila("Filtros", $"horario {(UseTimeFilter ? "sí" : "no")}  ·  M15 {(UseM15Confluence ? "sí" : "no")}  ·  " +
                                   $"registro {(LogRejectedSignals ? "sí" : "no")}", STCEstado.Neutro);
            _panel.Publicar();
        }

        // ─── Niveles de entrada/stop/TP en el chart ───────────────────────
        // Se dibujan en OnRender como caja de posición (STCNivelesEntrada): zona roja hasta
        // el stop, verde hasta el último objetivo, proyectada a la derecha de la vela de señal.
        // Devuelve un tag "NIV_<barra>" para que RegisterSignal la quite junto con su señal.
        private List<string> DibujarNiveles(bool isLong, int barNum,
                                     double entry, double stopP, double tp1P, double tp2P, double tp3P,
                                     int barsAgoOffset = 0)
        {
            if (TickSize <= 0) return new List<string>();
            // Valor real del tick del instrumento del gráfico (NQ $5, MNQ $0.50…)
            double valTick = Instrument != null ? Instrument.MasterInstrument.PointValue * TickSize : TickValue;
            _niveles.Agregar(barNum, isLong, entry, stopP, tp1P, tp2P, tp3P, valTick, TickSize);
            if (State == State.Realtime) ForceRefresh();
            return new List<string> { "NIV_" + barNum };
        }

        // Quita un objeto de una señal: los niveles viven en _niveles, el resto son dibujos de NT8
        private void QuitarDibujo(string tag)
        {
            int barra;
            if (tag.StartsWith("NIV_") && int.TryParse(tag.Substring(4), out barra)) _niveles.Quitar(barra);
            else RemoveDrawObject(tag);
        }

        // ─── Ventanas de horario de calidad (hora local del chart) ────────
        // Ventana 1: 10:00–11:30  |  Ventana 2: 14:00–15:30
        private bool EsHorarioCalidad()
        {
            double h = Time[0].TimeOfDay.TotalHours;
            return (h >= 10.0 && h <= 11.5) || (h >= 14.0 && h <= 15.5);
        }

        // ─── Log de señales rechazadas (solo en tiempo real) ──────────────
        private void LogRechazada(string direction, string setupType,
                                   string reason, string detail = "")
        {
            MarcarRechazo(direction, setupType, reason);
            if (!LogRejectedSignals || !_isRealtime || string.IsNullOrEmpty(_rejectedLogPath))
                return;
            try
            {
                double rsi = CurrentBar >= 20 ? RSI(Input, 14, 3)[0] : 0;
                double cwT = TickSize > 0 ? CloudWidth / TickSize : 0;
                double h   = Time[0].TimeOfDay.TotalHours;
                string ses = h >= 9.5  && h <= 11.5 ? "apertura"
                           : h >= 14.0 && h <= 15.5 ? "tarde-NY"
                           : h >= 11.5 && h <= 14.0 ? "mediodia" : "fuera-horario";
                string line =
                    $"{Time[0]:yyyy-MM-dd HH:mm:ss}," +
                    $"{Instrument?.FullName ?? "—"}," +
                    $"{direction},{setupType},{reason}," +
                    $"{_barsInCurrentColor},{cwT.ToString("F1", Inv)},{rsi.ToString("F1", Inv)},{ses}," +
                    $"\"{detail.Replace("\"", "'")}\"\n";
                lock (_logLock)
                    System.IO.File.AppendAllText(_rejectedLogPath, line);
            }
            catch { }
        }

        // ─── Registrar una señal y podar las más viejas ────────────────────
        // Recibe todos los tags dibujados para una señal (flecha, texto IA,
        // niveles de entrada) como un solo paquete; al superar
        // MaxSignalesVisibles (o al cambiar de sesión), el paquete más viejo se borra completo.
        private void RegisterSignal(List<string> tags)
        {
            // Día de sesión: la sesión de futuros empieza a la hora de reinicio (18:00)
            DateTime dia = Time[0].AddHours(24 - VWAPSessionResetHour).Date;
            while (SoloSenalesDelDia && _signalHistory.Count > 0 && _signalHistory.Peek().Key < dia)
                foreach (var tag in _signalHistory.Dequeue().Value)
                    QuitarDibujo(tag);
            _signalHistory.Enqueue(new KeyValuePair<DateTime, List<string>>(dia, tags));
            while (_signalHistory.Count > Math.Max(1, MaxSignalesVisibles))
                foreach (var tag in _signalHistory.Dequeue().Value)
                    QuitarDibujo(tag);
        }

        // ─── ✗ gris junto a la vela: señal bloqueada por un filtro ──────────
        // También en barras históricas (los filtros sí se aplican ahí), salvo el
        // horario: fuera de horario habría una ✗ en casi cada cruce.
        private void MarcarRechazo(string direction, string setupType, string reason)
        {
            if (!MarcarRechazadas || reason == "Horario") return;
            bool   isLong = direction == "LONG";
            string tag    = $"Rej_{CurrentBar}_{direction}";
            string txt    = reason == "DIA" ? "contra el día"
                          : reason == "M15" ? "M15 en contra"
                          : reason == "GAMMA" ? "gamma en contra"
                          : reason == "TECHO" ? "Techo cerca"
                          : reason == "PISO"  ? "Piso cerca"
                          : reason.ToLowerInvariant();
            double y = isLong ? Low[0] - TickSize * 8 : High[0] + TickSize * 8;
            Draw.Text(this, tag, false, $"✗ {(setupType == "TrendStart" ? "T1" : "T2")} {txt}", 0, y, 0,
                      Brushes.Gray, _fuenteRech, System.Windows.TextAlignment.Center,
                      Brushes.Transparent, Brushes.Transparent, 0);
            RegisterSignal(new List<string> { tag });
        }

        // ─── Reconstruir brushes con la opacidad actual ────────────────────
        private void RebuildBrushes()
        {
            byte a = (byte)Math.Max(5, Math.Min(255, RegionOpacity * 255 / 100));

            Color cu = ((SolidColorBrush)UpTrendColor).Color;
            _upBrush = new SolidColorBrush(Color.FromArgb(a, cu.R, cu.G, cu.B));
            _upBrush.Freeze();

            Color cd = ((SolidColorBrush)DownTrendColor).Color;
            _downBrush = new SolidColorBrush(Color.FromArgb(a, cd.R, cd.G, cd.B));
            _downBrush.Freeze();
        }

        // ─── Plots públicos ────────────────────────────────────────────────
        [Browsable(false)]
        [XmlIgnore]
        public Series<double> TriggerLine     => Values[0];

        [Browsable(false)]
        [XmlIgnore]
        public Series<double> SmoothTrendLine => Values[1];

        // ─── Propiedades de señal ──────────────────────────────────────────
        public bool   HasCrossUpSignal      => _hasCrossUpSignal;
        public bool   HasCrossDownSignal    => _hasCrossDownSignal;
        public bool   TouchedCloudFromAbove => _touchedCloudFromAbove;
        public bool   TouchedCloudFromBelow => _touchedCloudFromBelow;
        public double TriggerValue          => Values[0].IsValidDataPoint(0) ? Values[0][0] : 0;
        public double SmoothValue           => Values[1].IsValidDataPoint(0) ? Values[1][0] : 0;
        public double CloudWidth            => Math.Abs(TriggerValue - SmoothValue);
        public string CurrentCloudColor     => _lastColorWasUp ? "Up" : "Down";
        public int    BarsInCurrentColor    => _barsInCurrentColor;
        public bool   IsTrending            => _isTrending;
        public double CurrentVWAP           => _currentVWAP;
        public double PrevSessionHigh       => _prevHigh;
        public double PrevSessionLow        => _prevLow;
        public double PrevSessionClose      => _prevClose;
        public double SessionHigh           => _sesHigh;
        public double SessionLow            => _sesLow;
        public double AdxValue              => _adxTrend != null && _adxTrend.IsValidDataPoint(0) ? _adxTrend[0] : 0;

        // ─── Parámetros editables ──────────────────────────────────────────
        [NinjaScriptProperty]
        [Range(1, 200)]
        [Display(Name = "Período TriggerLine (EMA rápida)",
                 Description = "Período de la EMA rápida sobre el precio",
                 Order = 1, GroupName = "Parámetros")]
        public int TriggerPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, 200)]
        [Display(Name = "Período SmoothTrendLine (EMA de EMA)",
                 Description = "Período del segundo EMA aplicado sobre TriggerLine",
                 Order = 2, GroupName = "Parámetros")]
        public int SmoothPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, 50)]
        [Display(Name = "Barras mínimas en tendencia (pullback)",
                 Description = "La nube debe llevar al menos N barras en el mismo color antes de considerar un toque como retroceso Tipo 2",
                 Order = 3, GroupName = "Parámetros")]
        public int MinTrendBarsForPullback { get; set; }

        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Opacidad del fondo (%)",
                 Description = "Intensidad del color de fondo de la nube (1=casi transparente, 100=sólido)",
                 Order = 4, GroupName = "Visualización")]
        public int RegionOpacity { get; set; }

        [NinjaScriptProperty]
        [XmlIgnore]
        [Display(Name = "Color tendencia alcista",
                 Order = 5, GroupName = "Visualización")]
        public Brush UpTrendColor { get; set; }

        [Browsable(false)]
        public string UpTrendColorSerializable
        {
            get => Serialize.BrushToString(UpTrendColor);
            set => UpTrendColor = Serialize.StringToBrush(value);
        }

        [NinjaScriptProperty]
        [XmlIgnore]
        [Display(Name = "Color tendencia bajista",
                 Order = 6, GroupName = "Visualización")]
        public Brush DownTrendColor { get; set; }

        [Browsable(false)]
        public string DownTrendColorSerializable
        {
            get => Serialize.BrushToString(DownTrendColor);
            set => DownTrendColor = Serialize.StringToBrush(value);
        }

        [NinjaScriptProperty]
        [Display(Name = "Mostrar flechas en cruces",
                 Order = 7, GroupName = "Visualización")]
        public bool ShowSignalArrows { get; set; }

        // ─── Grupo 3. Validación IA ────────────────────────────────────────

        [NinjaScriptProperty]
        [Display(Name = "Mostrar flechas Tipo 2 (CloudPullback)",
                 Description = "Dibuja flechas lima/magenta cuando el precio toca la nube sin cruzar",
                 Order = 1, GroupName = "3. Validación IA")]
        public bool ShowType2Arrows { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Activar validación IA",
                 Description = "Llama a Claude/OpenAI para clasificar cada señal Tipo 2 antes de mostrar la flecha",
                 Order = 2, GroupName = "3. Validación IA")]
        public bool EnableAIValidation { get; set; }

        [NinjaScriptProperty]
        [System.ComponentModel.TypeConverter(typeof(STCIAProviderConverter))]
        [Display(Name = "Proveedor de IA",
                 Description = "Claude (Anthropic) u OpenAI",
                 Order = 3, GroupName = "3. Validación IA")]
        public string AIProvider { get; set; }

        [NinjaScriptProperty]
        [PasswordPropertyText(true)]
        [Display(Name = "API Key",
                 Description = "Clave de API del proveedor seleccionado",
                 Order = 4, GroupName = "3. Validación IA")]
        public string AIApiKey { get; set; }

        [NinjaScriptProperty]
        [Range(0.30, 0.99)]
        [Display(Name = "Confianza mínima IA",
                 Description = "Umbral mínimo de confianza para mostrar la señal como aprobada (0.60 = 60%)",
                 Order = 5, GroupName = "3. Validación IA")]
        public double AIMinConfidence { get; set; }

        [Display(Name = "Mostrar señal si la IA falla",
                 Description = "Si la consulta falla (timeout, red, clave, saturación) dibuja la señal igual, marcada 'IA no disponible'. Apagado = la señal se pierde.",
                 Order = 20, GroupName = "3. Validación IA")]
        public bool AIShowOnError { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Activar alertas de sonido",
                 Description = "Emite un beep de NT8 al detectar señales Tipo 1 y Tipo 2",
                 Order = 6, GroupName = "3. Validación IA")]
        public bool EnableAlerts { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Mostrar dashboard en chart",
                 Description = "Panel en esquina superior derecha con dirección de nube, última señal y decisión de IA",
                 Order = 7, GroupName = "3. Validación IA")]
        public bool ShowDashboard { get; set; }

        // Posición del panel (se guarda con el workspace al moverlo; no se muestran en la ventana)
        [Browsable(false)]
        public double DashboardX { get; set; }
        [Browsable(false)]
        public double DashboardY { get; set; }
        [Browsable(false)]
        public bool DashboardMinimized { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro confluencia M15",
                 Description = "Solo muestra señales Tipo 2 si la EMA de 20 períodos en M15 está alineada con la dirección",
                 Order = 8, GroupName = "3. Validación IA")]
        public bool UseM15Confluence { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro horario de calidad",
                 Description = "Solo muestra señales en 10:00–11:30 y 14:00–15:30 (hora local del chart). Bloquea apertura caótica y mediodía de bajo volumen.",
                 Order = 9, GroupName = "3. Validación IA")]
        public bool UseTimeFilter { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Log señales rechazadas (CSV)",
                 Description = "Guarda en Documentos\\NinjaTrader 8\\STC_rechazadas_YYYYMMDD.csv cada señal bloqueada por horario, M15 o IA",
                 Order = 10, GroupName = "3. Validación IA")]
        public bool LogRejectedSignals { get; set; }

        [Range(1, 500)]
        [Display(Name = "Señales visibles hacia atrás",
                 Description = "Cuántas señales (flechas con sus niveles, ✗ de la IA y ✗ de filtros) quedan en el gráfico, contando desde la más reciente hacia atrás. Incluye días anteriores salvo que actives 'Solo las del día'.",
                 Order = 11, GroupName = "3. Validación IA")]
        public int MaxSignalesVisibles { get; set; }

        [Display(Name = "Solo las del día",
                 Description = "Encendido: al empezar una sesión nueva se borran las señales del día anterior (y además aplica el máximo de arriba).",
                 Order = 13, GroupName = "3. Validación IA")]
        public bool SoloSenalesDelDia { get; set; }

        [Display(Name = "Marcar señales bloqueadas por filtros (✗)",
                 Description = "Pone una ✗ gris con el motivo (contra el día, extendido, M15, BigFlow, gamma) donde hubo señal pero un filtro la bloqueó. No marca las de fuera de horario.",
                 Order = 12, GroupName = "3. Validación IA")]
        public bool MarcarRechazadas { get; set; }

        // ─── Grupo 4. Niveles de Entrada ──────────────────────────────────

        [NinjaScriptProperty]
        [Display(Name = "Mostrar niveles Entrada/Stop/TP",
                 Description = "Dibuja en el chart las líneas de entrada, stop loss y objetivos al detectar cada señal",
                 Order = 1, GroupName = "4. Niveles de Entrada")]
        public bool ShowEntryLevels { get; set; }

        [NinjaScriptProperty]
        [Range(1, 30)]
        [Display(Name = "Buffer stop (ticks)",
                 Description = "Ticks por debajo del mínimo (LONG) o encima del máximo (SHORT) para calcular el stop loss",
                 Order = 2, GroupName = "4. Niveles de Entrada")]
        public int LevelStopBufferTicks { get; set; }

        [NinjaScriptProperty]
        [Range(1.0, 10.0)]
        [Display(Name = "Ratio TP1 (múltiplo de riesgo)",
                 Description = "TP1 = distancia_stop × este_valor  (2.0 = 2R, mínimo 2:1)",
                 Order = 3, GroupName = "4. Niveles de Entrada")]
        public double LevelTP1Ratio { get; set; }

        [NinjaScriptProperty]
        [Range(1.0, 20.0)]
        [Display(Name = "Ratio TP2 (múltiplo de riesgo)",
                 Description = "TP2 = distancia_stop × este_valor  (4.0 = 4R, extensión de tendencia)",
                 Order = 4, GroupName = "4. Niveles de Entrada")]
        public double LevelTP2Ratio { get; set; }

        // Niveles iguales a STCFollower (sin [NinjaScriptProperty]: no cambia el factory).
        // Encendido: se ignoran buffer/TP1/TP2 de arriba y se usan estos.
        [Display(Name = "Niveles iguales a la estrategia",
                 Description = "Pinta el mismo stop y TP1/TP2/TP3 que usaría STCFollower. Apagado = buffer y ratios de arriba (2R/4R).",
                 Order = 5, GroupName = "4. Niveles de Entrada")]
        public bool NivelesComoEstrategia { get; set; }

        [Range(0, 50)]
        [Display(Name = "Estrategia: buffer stop (ticks)", Order = 6, GroupName = "4. Niveles de Entrada")]
        public int EstStopBufferTicks { get; set; }

        [Range(0.1, 10.0)]
        [Display(Name = "Estrategia: stop mínimo (× ATR14)", Order = 7, GroupName = "4. Niveles de Entrada")]
        public double EstStopATRMult { get; set; }

        [Range(1, 400)]
        [Display(Name = "Estrategia: stop mínimo (ticks)", Order = 8, GroupName = "4. Niveles de Entrada")]
        public int EstMinStopTicks { get; set; }

        [Range(0.1, 10.0)]
        [Display(Name = "Estrategia: stop del cruce (× ancho de nube)", Order = 9, GroupName = "4. Niveles de Entrada")]
        public double EstStopNubeMult { get; set; }

        [Range(0.1, 20.0)]
        [Display(Name = "Estrategia: TP1 (× riesgo)", Order = 10, GroupName = "4. Niveles de Entrada")]
        public double EstTP1Ratio { get; set; }

        [Range(0.1, 20.0)]
        [Display(Name = "Estrategia: TP2 (× riesgo)", Order = 11, GroupName = "4. Niveles de Entrada")]
        public double EstTP2Ratio { get; set; }

        [Range(0.0, 20.0)]
        [Display(Name = "Estrategia: TP3 (× riesgo, 0 = no pintar)", Order = 12, GroupName = "4. Niveles de Entrada")]
        public double EstTP3Ratio { get; set; }

        private double RatioTP1 => NivelesComoEstrategia ? EstTP1Ratio : LevelTP1Ratio;
        private double RatioTP2 => NivelesComoEstrategia ? EstTP2Ratio : LevelTP2Ratio;
        private double RatioTP3 => NivelesComoEstrategia ? EstTP3Ratio : 0;

        // ─── Grupo 5. VWAP y Sesión (sin [NinjaScriptProperty] — no altera el factory) ──

        [Display(Name = "Mostrar VWAP intradiario",
                 Description = "Línea amarilla punteada con el VWAP calculado desde el inicio de la sesión",
                 Order = 1, GroupName = "5. VWAP y Sesión")]
        public bool ShowVWAP { get; set; }

        [Display(Name = "Valor del tick ($)",
                 Description = "Solo de respaldo: el riesgo en $ se calcula con el valor real del instrumento del gráfico (NQ $5 · MNQ $0.50 · ES $12.50 · MES $1.25 por tick).",
                 Order = 2, GroupName = "5. VWAP y Sesión")]
        public double TickValue { get; set; }

        [Range(0, 23)]
        [Display(Name = "Hora de inicio de sesión (reset VWAP)",
                 Description = "Hora local del chart en que inicia la sesión Globex. CME futuros US = 18 (6 PM ET). Para VWAP solo RTH usar 9.",
                 Order = 3, GroupName = "5. VWAP y Sesión")]
        public int VWAPSessionResetHour { get; set; }

        // ─── Grupo 7. Filtro de Mercado (sin [NinjaScriptProperty] — no altera el factory) ──
        // Solo afecta las flechas/alertas del indicador. STCFollower aplica su
        // propio filtro (mismos cálculos, parámetros de la estrategia).

        [Display(Name = "Filtrar precio alejado de la nube",
                 Description = "No dibuja flechas cuando el cierre está demasiado lejos del borde de la nube en la dirección de la señal",
                 Order = 1, GroupName = "7. Filtro de Mercado")]
        public bool UseMarketFilter { get; set; }

        [Range(0.1, 20.0)]
        [Display(Name = "Extensión máx. desde la nube (× ATR)",
                 Description = "Distancia del cierre al borde de la nube, en múltiplos del ATR(50). Por encima = precio demasiado alejado",
                 Order = 2, GroupName = "7. Filtro de Mercado")]
        public double MktMaxExtensionATR { get; set; }

        [Display(Name = "Solo a favor del día",
                 Description = "Largos solo por encima de la apertura de las 9:30, cortos solo por debajo (igual que STCFollower).",
                 Order = 3, GroupName = "7. Filtro de Mercado")]
        public bool UseDayDirection { get; set; }

        [Range(0.0, 10.0)]
        [Display(Name = "Margen a favor del día (× ATR14)",
                 Description = "Cuánto debe haber avanzado el precio desde la apertura 9:30 en la dirección de la señal.",
                 Order = 4, GroupName = "7. Filtro de Mercado")]
        public double DayDirectionATR { get; set; }

        // ─── Grupo 8. BigFlow (sin [NinjaScriptProperty] — no altera el factory) ──
        // Solo afecta las flechas/alertas del indicador en el chart. Hospedado en
        // STCFollower no se usa: la estrategia aplica su propio filtro BigFlow.

        [Display(Name = "Leer BigFlow (GammaContext)",
                 Description = "Lee los niveles BigFlow: dashboard, marca BF✓ y contexto para la IA. Requiere GammaContext v1.5+ con licencia; en histórico, Tick Replay.",
                 Order = 1, GroupName = "8. BigFlow (GammaContext)")]
        public bool UseBigFlowFilter { get; set; }

        [Display(Name = "Bloquear si el nivel en contra está cerca",
                 Description = "Apagado (recomendado) = solo informa. Encendido = no dibuja la flecha si el nivel BigFlow en contra está más cerca que el espacio mínimo.",
                 Order = 2, GroupName = "8. BigFlow (GammaContext)")]
        public bool BigFlowBlockRoom { get; set; }

        [Range(0.1, 5.0)]
        [Display(Name = "Espacio mínimo hasta el nivel (× riesgo)",
                 Description = "1.0 = el nivel BigFlow en contra debe estar al menos a 1 vez la distancia al stop (equivale al TP1 de STCFollower).",
                 Order = 2, GroupName = "8. BigFlow (GammaContext)")]
        public double BigFlowRoomRisk { get; set; }

        [Display(Name = "Modo ConsistentBidAsk (apagado = BigTrades)", Order = 3, GroupName = "8. BigFlow (GammaContext)")]
        public bool BigFlowConsistentBidAsk { get; set; }

        [Range(1, 100000)]
        [Display(Name = "Volumen mínimo de burbuja", Order = 4, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowMinVolume { get; set; }

        [Range(1, 60000)]
        [Display(Name = "Ventana de agregación (ms)", Order = 5, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowAggWindowMs { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Barras para extremo", Order = 6, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowExtremeBars { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Tolerancia de extremo (ticks)", Order = 7, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowExtremeTolTicks { get; set; }

        [Display(Name = "Licencia (vacío = la del GEX Panel)", Order = 8, GroupName = "8. BigFlow (GammaContext)")]
        public string BigFlowLicenseKey { get; set; }

        [Display(Name = "Exigir confirmación (nivel a favor en la nube)",
                 Description = "LONG: soporte BigFlow bajo el precio dentro/cerca de la nube. SHORT: resistencia. Apagado = solo marca BF✓ junto a la flecha.",
                 Order = 9, GroupName = "8. BigFlow (GammaContext)")]
        public bool BigFlowRequireFavor { get; set; }

        [Range(0.0, 5.0)]
        [Display(Name = "Cercanía del nivel a la nube (× ATR)",
                 Description = "0 = el nivel debe estar dentro de la nube. 0.5 = hasta media ATR(50) por fuera del borde.",
                 Order = 10, GroupName = "8. BigFlow (GammaContext)")]
        public double BigFlowFavorATR { get; set; }

        // ─── Grupo 9. Niveles GammaContext (Techo / Piso) ─────────────────
        [Display(Name = "Mostrar Techo y Piso de GammaContext",
                 Description = "Techo = Call Wall, Piso = Put Wall. Marca la distancia en puntos desde la vela actual. Lee el GEX Panel abierto (o un GCIGexLevels en el gráfico); sin GammaContext no dibuja nada.",
                 Order = 1, GroupName = "9. Niveles GammaContext")]
        public bool ShowGexLevels { get; set; }

        [Display(Name = "Vencimiento", Description = "IgualQueElPanel = el que esté seleccionado en el GEX Panel (los números coinciden con los que ves). Todos = estructura completa. Si el elegido lleva más de 10 min sin actualizarse se usa uno al día y se avisa.",
                 Order = 2, GroupName = "9. Niveles GammaContext")]
        public STCGexVencimiento GexExpiracion { get; set; }

        [Display(Name = "Dibujar líneas a lo ancho", Order = 3, GroupName = "9. Niveles GammaContext")]
        public bool GexDrawLines { get; set; }

        [Display(Name = "Mostrar también el Flip", Order = 4, GroupName = "9. Niveles GammaContext")]
        public bool GexShowFlip { get; set; }

        // Posición de las etiquetas movidas a mano (se guarda con el workspace)
        [Browsable(false)]
        public string GexLabelOffsets { get; set; }

        [Display(Name = "Marcar confirmación gamma en las señales (Γ✓ / Γ✗)",
                 Description = "Evalúa en cada señal las 4 preguntas del curso (régimen, distancia al Flip, espacio, sesgo net DEX), marca Γ✓ si ninguna está en contra y Γ✗ si alguna lo está, y lo registra en STC_Gamma_Indicador_yyyyMMdd.csv. Con IA, el contexto se envía también al modelo.",
                 Order = 5, GroupName = "9. Niveles GammaContext")]
        public bool GexMarkSignals { get; set; }

        [Display(Name = "Ocultar señales con Γ✗ (filtro)",
                 Description = "Sin validar: apagado = solo marca y registra.",
                 Order = 6, GroupName = "9. Niveles GammaContext")]
        public bool GexBlockSignals { get; set; }

        [Range(0, 500)]
        [Display(Name = "Zona sin operar alrededor del Flip (pts)", Order = 7, GroupName = "9. Niveles GammaContext")]
        public double GexFlipPts { get; set; }

        [Range(0, 500)]
        [Display(Name = "Espacio mínimo hasta el siguiente nivel (pts)", Order = 8, GroupName = "9. Niveles GammaContext")]
        public double GexEspacioPts { get; set; }

        [Display(Name = "Sin señal si el Techo/Piso está cerca",
                 Description = "LARGO: no da señal si el Techo (Call Wall) está a menos de N × stop por encima. CORTO: igual con el Piso (Put Wall) por debajo. Sin GammaContext no hace nada. Solo en tiempo real.",
                 Order = 9, GroupName = "9. Niveles GammaContext")]
        public bool GexBloquearPared { get; set; }

        [Range(0.0, 10.0)]
        [Display(Name = "Espacio mínimo hasta Techo/Piso (× stop)", Order = 10, GroupName = "9. Niveles GammaContext")]
        public double GexParedMinR { get; set; }

        // La línea de parámetros del gráfico mostraba la API Key en claro: solo el nombre.
        public override string DisplayName { get { return Name; } }

        // ─── Accessor del plot VWAP ────────────────────────────────────────
        [Browsable(false)]
        [XmlIgnore]
        public Series<double> VWAPLine => Values[2];

        // ─── Grupo 6. Filtro de Tendencia ──────────────────────────────────
        // ADXPeriod/ADXMinTrend SÍ son [NinjaScriptProperty]: el host (STCFollower)
        // los pasa por el factory para que el régimen mostrado en el dashboard
        // del indicador coincida con el umbral real que usa el filtro de entrada,
        // en vez de quedarse fijo en el default sin importar cómo se calibre
        // la estrategia por instrumento.

        [Display(Name = "Mostrar régimen (rango/tendencia)",
                 Description = "Agrega al dashboard si el mercado está en tendencia o en rango, según ADX",
                 Order = 1, GroupName = "6. Filtro de Tendencia")]
        public bool ShowTrendRegime { get; set; }

        [NinjaScriptProperty]
        [Range(1, 50)]
        [Display(Name = "Período ADX",
                 Description = "Período del ADX usado para clasificar el régimen de mercado",
                 Order = 2, GroupName = "6. Filtro de Tendencia")]
        public int ADXPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Umbral ADX (mín. para tendencia)",
                 Description = "Por debajo de este valor se considera mercado en rango",
                 Order = 3, GroupName = "6. Filtro de Tendencia")]
        public int ADXMinTrend { get; set; }
    }
}
