// ============================================================
// STCFollower.cs — Estrategia réplica de señales SmoothTrendCloud
// Proyecto: SmoothTrendAI  |  Prefijo: STC
//
// Entra exactamente cuando el indicador SmoothTrendCloud marca flecha:
//   Tipo 1 (TrendStart)    → cruce de TriggerLine sobre SmoothTrendLine
//   Tipo 2 (CloudPullback) → toque de nube + N barras en tendencia
//
// Gestión: stop calculado + TP1 (2 ctrs 1:1) + TP2 (2 ctrs 2:1) + TP3 (2 ctrs 3:1).
// NT8 maneja todos los fills nativamente via brackets de 3 slots.
// ============================================================
#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
using NinjaTrader.NinjaScript.Indicators;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public class STCFollower : Strategy
    {
        // ─── Módulos ──────────────────────────────────────────────────────────
        private SmoothTrendCloud _cloud;
        private STARiskManager   _riskManager;
        private STATradeJournal  _journal;

        // ─── Estado de posición ────────────────────────────────────────────────
        private bool           _positionOpen;
        private bool           _entrySubmitted;
        private string         _activeDirection;
        private string         _activeSetupType;
        private double         _activeEntryPrice;
        private double         _activeStopPrice;
        private double         _activeTarget1;
        private double         _activeTarget2;
        private double         _activeTarget3;
        private STATradeRecord _activeRecord;

        // ─── Breakeven ────────────────────────────────────────────────────────
        private bool _breakEvenTriggered;

        // ─── Auxiliares ───────────────────────────────────────────────────────
        private DateTime _lastDailyReset  = DateTime.MinValue;
        private DateTime _lastWeeklyReset = DateTime.MinValue;
        private int      _lastSetupBar    = -999;
        private double   _lastExitPrice   = 0;
        private ADX      _adx;
        private STCMarketFilter _mkt;   // rango / volatilidad / extensión respecto a la nube

        // BigFlow (GammaContext v1.5, opcional): niveles de operaciones grandes
        private STCBigFlowLink _bf;
        private StreamWriter   _bfCsv;
        private string         _bfCsvBase;
        private string         _bfDash = "—  desactivado";
        private string         _bfIA   = "";
        private STCGexNiveles  _gex;   // Techo/Piso GammaContext
        private DateTime       _ultTablero = DateTime.MinValue;
        private STCGammaConf   _gammaConf;   // confirmación gamma de la señal en curso (viaja a la IA)
        private STCPanel       _panel;             // tablero arrastrable               // resumen BigFlow para la IA (cultura invariante)

        // ── Validación IA (solo registro: opina, no bloquea) ────────────────
        private volatile string _iaDash = "—  desactivada";
        private volatile bool   _iaConsultada;   // hasta la primera consulta el tablero muestra si está encendida
        // Opinión de la IA dibujada junto a la entrada: la respuesta llega en otro hilo y
        // se dibuja en el contexto de NT8; al recargar se toma del registro STC_IA_Follower.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _pendientes =
            new System.Collections.Concurrent.ConcurrentQueue<Action>();
        private Dictionary<string, STCIA.Decision> _iaHist = new Dictionary<string, STCIA.Decision>();

        // ✗ de señales bloqueadas por filtros (solo las del día, las N más recientes)
        private readonly Queue<KeyValuePair<DateTime, string>> _marcas = new Queue<KeyValuePair<DateTime, string>>();
        private NinjaTrader.Gui.Tools.SimpleFont _fuenteMarca;

        // Atribución de salida: qué bracket causó el último fill de cierre
        private bool   _tp1Hit;
        private bool   _tp2Hit;
        private bool   _tp3Hit;
        private string _lastFillReason;

        // Contratos efectivos por slot (recortados una vez al iniciar si
        // ContratoTP1+TP2+TP3 excede MaxContracts) — ver State.DataLoaded
        private int _effTp1Qty;
        private int _effTp2Qty;
        private int _effTp3Qty;

        // Contratos realmente enviados por slot en el trade activo (para no
        // enviar salidas a slots que no se abrieron: modo 1 o 2 contratos)
        private int _actTp1Qty;
        private int _actTp2Qty;
        private int _actTp3Qty;

        // Tiempo en posición
        private int _entryBar = -1;

        // Prior day S/R
        private double _priorDayHigh = double.MaxValue;
        private double _priorDayLow  = double.MinValue;
        private double _currentDayHigh;
        private double   _rthOpen = double.NaN;      // apertura de las 9:30 (sesión regular)
        private DateTime _rthDate = DateTime.MinValue;
        private double _currentDayLow;

        // Tasa de barras (rolling 60 min)
        private readonly Queue<DateTime> _barTimes = new Queue<DateTime>();

        // Estado visible en el tablero — razón del último bloqueo o "✓ ENTRADA"
        private string _dashSignalStatus = "—  sin señal";

        // ─── Nube visual ──────────────────────────────────────────────────────
        private SolidColorBrush _cloudUpBrush;
        private SolidColorBrush _cloudDownBrush;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "STCFollower — Réplica exacta de señales SmoothTrendCloud sin filtros adicionales";
                Name        = "STCFollower";
                Calculate   = Calculate.OnBarClose;
                IsOverlay   = true;
                BarsRequiredToTrade          = 30;
                IsExitOnSessionCloseStrategy = true;
                ExitOnSessionCloseSeconds    = 30;
                StartBehavior                = StartBehavior.WaitUntilFlat;
                IsFillLimitOnTouch           = false;
                Slippage                     = 0;
                EntriesPerDirection          = 3;   // n1=TP1 + n2=TP2 + n3=TP3, tres slots en la misma dirección

                // Nube
                TriggerPeriod           = 12;
                SmoothPeriod            = 12;
                MinTrendBarsForPullback = 8;

                // Qué señales operar
                EnterOnTipo1 = true;
                EnterOnTipo2 = true;

                // Riesgo
                AccountCapital      = 50_000.0;
                RiskPctPerTrade     = 0.005;
                MaxContracts        = 6;
                StopCloudMultiplier = 1.5;
                StopBufferTicks     = 6;
                StopATRMultiplier   = 1.5;
                MinStopTicks        = 20;
                UseFixedContracts   = true;
                FixedContracts      = 6;
                ContratoTP1         = 4;
                ContratoTP2         = 1;
                ContratoTP3         = 1;
                MaxContratosNQ      = 1;   // 2026-12-28: en NQ (mini) operar 1 solo contrato; MNQ sigue con 6
                MaxDailyLossPctNQ   = 0.03;  // NQ: 1 pérdida ≈ $750 = 1.5% → con 3% caben 2, igual que MNQ
                MaxWeeklyLossPctNQ  = 0.10;
                TP1Ratio            = 1.0;
                TP2Ratio            = 2.0;
                TP3Ratio            = 3.0;

                // Breakeven
                UseBreakEven       = true;
                BreakEvenPoints    = 0;    // 0 = activar en TP1
                BreakEvenLockTicks = 4;

                // Límites diarios y semanales
                MaxDailyLossPct  = 0.015;
                MaxDailyTrades   = 2;   // 2026-12-28: con la regla del día, 2/día mejoró ambos periodos simulados
                MaxConsecLosses  = 2;
                MaxWeeklyTrades  = 30;
                MaxWeeklyLossPct = 0.05;

                // Sesión
                UseTimeFilter     = true;
                HoraInicio        = 1000;   // 10:00 — mercado maduro post-apertura
                HoraFin           = 1500;   // 15:00 — antes del cierre errático

                // ADX: filtro de mercado lateral/neutral
                UseADXFilter      = true;
                ADXPeriod         = 14;
                ADXMinTrend       = 15;     // MNQ Range100: H-L constante aplana ADX → umbral 15

                // Condiciones de mercado (ver STCMarketFilter)
                // Validación 2026-12-10 (MNQ jun–dic, 321 trades reales + 2047 señales
                // simuladas): rango y volatilidad NO mejoraron resultados (lo bloqueado
                // rendía igual o mejor) → apagados por defecto. Solo la extensión mostró
                // una mejora consistente (débil) con umbral ~0.5–0.75 ATR. 2026-12-31: con señales
                // reales 18–30 dic lo bloqueado entre 0.75 y 1.0 ATR rindió +0.4R/op → umbral 1.0.
                UseRangeFilter      = false;
                ChopMax             = 61.8;  // Choppiness(14) > 61.8 = rango
                MaxCloudFlips       = 3;     // >3 cambios de color de nube en 30 barras = whipsaw
                UseVolatilityFilter = false;
                VolSpikeMax         = 3.0;   // ATR5/ATR50 o velocidad de barras 5/50 > 3× = spike
                UseExtensionFilter  = true;
                MaxExtensionATR     = 1.0;   // cierre a >1.0 ATR del borde de la nube = extendido

                // A favor del día (2026-12-28): largos solo por encima de la apertura de las 9:30,
                // cortos solo por debajo, con margen en ATR(14). En la simulación jun–dic redujo
                // las pérdidas en los dos periodos (ajuste y prueba).
                UseDayDirection     = true;
                DayDirectionATR     = 0.5;

                // BigFlow (GammaContext v1.5) — encendido por decisión del usuario (2026-12-17),
                // aún sin validar con Tick Replay. Sin GammaContext/licencia o sin datos
                // (histórico sin Tick Replay) el filtro no bloquea nada: deja pasar la señal.
                UseBigFlow              = true;
                UseBigFlowRoomFilter    = false;   // 2026-12-28: en vivo no mejoró resultados; queda en solo registro
                BigFlowRoomFactor       = 1.0;   // el nivel en contra debe estar más allá de 1.0 × distancia a TP1
                BigFlowConsistentBidAsk = false; // false = BigTrades
                BigFlowMinVolume        = 50;
                BigFlowAggWindowMs      = 300;
                BigFlowExtremeBars      = 20;
                BigFlowExtremeTolTicks  = 4;
                BigFlowLicenseKey       = "";    // vacío = la del GEX Panel de GammaContext
                BigFlowLogCsv           = true;

                UseAIValidation         = false;
                AIApiKey                = "";
                AIMinConfidence         = 0.60;
                UseGexLevels            = true;    // 2026-12-29: Techo/Piso de GammaContext, solo registro
                GexExpiracion          = STCGexVencimiento.IgualQueElPanel;   // los mismos números que se ven en el panel
                GexDrawOnChart          = true;
                MarcarBloqueadas        = true;
                MaxMarcasVisibles       = 3;
                SoloMarcasDelDia        = false;
                UseGexRoomFilter        = true;    // 2026-12-31: sin entrada si el Techo/Piso está a < 1 stop (sin GammaContext no hace nada)
                GexMinRoomR             = 1.0;
                GexLabelOffsets         = "";
                UseGexConfirm           = false;   // bloquear con Γ✗: sin validar
                GexFlipPts              = 50;
                GexEspacioPts           = 50;
                BigFlowRequireFavor     = false; // true = sin nivel a favor en la nube no hay entrada
                BigFlowFavorATR         = 0.5;   // "cerca de la nube" = a ≤ 0.5 ATR(50) del borde

                // Cooldown: evitar doble entrada en el mismo pullback
                SetupCooldownBars = 3;

                // Entrada y calidad
                UseLimitEntry        = false;
                LimitOffsetTicks     = 2;
                UseMinRR             = false; // Con TP1Ratio=1.0 el R:R al TP1 siempre es 1.0 → no filtrar
                MinRR                = 1.0;
                UseTimeExit          = true;
                MaxBarsInTrade       = 15;
                UseSRFilter          = true;
                SRDistanceTicks      = 20;  // MNQ: 10t=2.5pts sin efecto real, 20t=5pts significativo
                UseBarRateFilter     = true;
                MinBarsPerHour       = 10;  // MNQ RTH raramente baja de 15 bar/h; 10 filtra iliquidez real
                MaxBarsPerHour       = 120;
                UseAdaptiveSizing    = false;
                AdaptiveSizingThreshold = 40;

                // Visualización
                ShowCloudInStrategy = true;
                ShowDashboard       = true;
                DashboardPosition   = TextPosition.TopRight;
                DashboardX          = -9999;   // -9999 = usar 'Posición del tablero'
                DashboardY          = -9999;
                DashboardMinimized  = false;
            }
            else if (State == State.Configure)
            {
                AddPlot(new Stroke(Brushes.DodgerBlue, 2), PlotStyle.Line, "TriggerLine");
                AddPlot(new Stroke(Brushes.Gold,        2), PlotStyle.Line, "SmoothTrendLine");

                _riskManager = new STARiskManager
                {
                    AccountCapital         = AccountCapital,
                    RiskPctPerTrade        = RiskPctPerTrade,
                    MaxContracts           = MaxContracts,
                    StopCloudMultiplier    = StopCloudMultiplier,
                    StopBufferTicks        = StopBufferTicks,
                    StopATRMultiplier      = StopATRMultiplier,
                    MinStopTicks           = MinStopTicks,
                    TrailAfterTP1          = false,
                    TrendStart_TP1Mult     = TP1Ratio,
                    TrendStart_TP2Mult     = TP2Ratio,
                    CloudPullback_TP1Mult  = TP1Ratio,
                    CloudPullback_TP2Mult  = TP2Ratio,
                    MaxDailyLossPct        = MaxDailyLossPct,
                    MaxDailyTrades         = MaxDailyTrades,
                    MaxConsecutiveLosses   = MaxConsecLosses,
                    MaxTrendStartPerDay    = MaxDailyTrades,
                    MaxCloudPullbackPerDay = MaxDailyTrades,
                    TrailingATRMultiplier  = 1.5,
                    MaxDailyProfitPct      = 1.0,
                    MaxWeeklyTrades        = MaxWeeklyTrades,
                    MaxWeeklyLossPct       = MaxWeeklyLossPct
                };

                _journal = new STATradeJournal();
            }
            else if (State == State.DataLoaded)
            {
                _marcas.Clear();
                _fuenteMarca = new NinjaTrader.Gui.Tools.SimpleFont("Arial", 10);
                _iaHist = UseAIValidation
                    ? STCIA.LeerDecisiones("STC_IA_Follower_", "_v2.csv", 7)
                    : new Dictionary<string, STCIA.Decision>();

                _cloud = SmoothTrendCloud(
                    TriggerPeriod, SmoothPeriod, MinTrendBarsForPullback,
                    10, Brushes.Cyan, Brushes.Orange,
                    false, false, false, "Claude", "", 0.60,
                    false, false, false, false, false, false,
                    3, 2.0, 4.0, ADXPeriod, ADXMinTrend);

                _cloudUpBrush   = new SolidColorBrush(Color.FromArgb(28, 0, 180, 255));
                _cloudDownBrush = new SolidColorBrush(Color.FromArgb(28, 255, 120, 0));
                _cloudUpBrush.Freeze();
                _cloudDownBrush.Freeze();

                _journal.Open(Instrument.FullName, Account?.Name, "STCFollower");
                _adx = ADX(ADXPeriod);
                _mkt = new STCMarketFilter
                {
                    UseChop         = UseRangeFilter,
                    ChopMax         = ChopMax,
                    UseFlips        = UseRangeFilter,
                    MaxFlips        = MaxCloudFlips,
                    UseVolSpike     = UseVolatilityFilter,
                    VolSpikeMax     = VolSpikeMax,
                    UseExtension    = UseExtensionFilter,
                    MaxExtensionATR = MaxExtensionATR
                };

                if (UseBigFlow) IniciarBigFlow();

                // ── Tope de contratos: ContratoTP1+TP2+TP3 nunca debe superar
                // MaxContracts, sin importar qué se configure en los 3 campos.
                // Se calcula una sola vez al iniciar; recorta primero TP3, luego
                // TP2, dejando TP1 con mínimo 1 (prioriza el objetivo más cercano).
                if (UseFixedContracts)
                {
                    _effTp1Qty = Math.Max(1, ContratoTP1);
                    _effTp2Qty = Math.Max(0, ContratoTP2);
                    _effTp3Qty = Math.Max(0, ContratoTP3);

                    int totalConfigurado = _effTp1Qty + _effTp2Qty + _effTp3Qty;
                    if (totalConfigurado > MaxContracts)
                    {
                        int exceso = totalConfigurado - MaxContracts;
                        int recorte = Math.Min(_effTp3Qty, exceso); _effTp3Qty -= recorte; exceso -= recorte;
                        recorte = Math.Min(_effTp2Qty, exceso); _effTp2Qty -= recorte; exceso -= recorte;
                        recorte = Math.Min(_effTp1Qty - 1, exceso); _effTp1Qty -= recorte; exceso -= recorte;

                        Print($"[STCFollower] ⚠ Contratos configurados (TP1={ContratoTP1}+TP2={ContratoTP2}+TP3={ContratoTP3}={totalConfigurado}) " +
                              $"superan MaxContracts={MaxContracts}. Entrando con TP1={_effTp1Qty} TP2={_effTp2Qty} TP3={_effTp3Qty} " +
                              $"(total={_effTp1Qty + _effTp2Qty + _effTp3Qty}) — ajusta el template para que coincida.");
                    }
                }

                // ── Tope propio para NQ (mini): misma lógica de recorte, TP1 conserva mínimo 1.
                _topeInstrumento = EsNQ() && MaxContratosNQ > 0 ? MaxContratosNQ : 0;

                // ── Límites de pérdida propios para NQ (1 NQ = 10 MNQ: con los de MNQ se detendría a la 1ª pérdida)
                if (EsNQ() && _riskManager != null)
                {
                    if (MaxDailyLossPctNQ  > 0) _riskManager.MaxDailyLossPct  = MaxDailyLossPctNQ;
                    if (MaxWeeklyLossPctNQ > 0) _riskManager.MaxWeeklyLossPct = MaxWeeklyLossPctNQ;
                    Print($"[STCFollower] NQ: pérdida diaria máx {_riskManager.MaxDailyLossPct:P1} (${AccountCapital * _riskManager.MaxDailyLossPct:F0}), " +
                          $"semanal {_riskManager.MaxWeeklyLossPct:P1} (${AccountCapital * _riskManager.MaxWeeklyLossPct:F0})");
                }
                if (UseFixedContracts && _topeInstrumento > 0)
                {
                    int total = _effTp1Qty + _effTp2Qty + _effTp3Qty;
                    if (total > _topeInstrumento)
                    {
                        int exceso = total - _topeInstrumento;
                        int recorte = Math.Min(_effTp3Qty, exceso); _effTp3Qty -= recorte; exceso -= recorte;
                        recorte = Math.Min(_effTp2Qty, exceso); _effTp2Qty -= recorte; exceso -= recorte;
                        recorte = Math.Min(_effTp1Qty - 1, exceso); _effTp1Qty -= recorte;
                        Print($"[STCFollower] NQ: tope de {_topeInstrumento} contrato(s) → TP1={_effTp1Qty} TP2={_effTp2Qty} TP3={_effTp3Qty}");
                    }
                }
            }
            else if (State == State.Historical)
            {
                if (ShowDashboard && ChartControl != null)
                {
                    bool izq = DashboardPosition == TextPosition.TopLeft || DashboardPosition == TextPosition.BottomLeft;
                    bool abajo = DashboardPosition == TextPosition.BottomLeft || DashboardPosition == TextPosition.BottomRight;
                    _panel = new STCPanel
                    {
                        X = DashboardX > -9000 ? (float)DashboardX : (izq ? 10f : -1f),
                        Y = DashboardY > -9000 ? (float)DashboardY : (abajo ? 100000f : 30f),
                        Minimizado = DashboardMinimized
                    };
                    _panel.Cambio = (x, y, min) => { DashboardX = x; DashboardY = y; DashboardMinimized = min; };
                    RemoveDrawObject("STC_Dashboard");
                    ChartControl.Dispatcher.InvokeAsync(() => _panel?.Conectar(ChartControl, ChartPanel));
                }
                if (UseGexLevels)
                {
                    _gex = new STCGexNiveles(Instrument?.MasterInstrument?.Name, GexExpiracion) { Offsets = GexLabelOffsets };
                    _gex.Cambio = o => GexLabelOffsets = o;
                    _gex.Log = linea => Print(linea);
                    if (ChartControl != null && GexDrawOnChart)
                    {
                        var g = _gex;
                        ChartControl.Dispatcher.InvokeAsync(() => g.Conectar(ChartControl));
                    }
                }
            }
            else if (State == State.Realtime)
            {
                _riskManager.ResetDaily();
                _lastDailyReset = DateTime.Today;

                // Pre-poblar la cola de BarRate con barras recientes para no arrancar
                // en cero tras un reinicio/recarga. Sin esto, el filtro bloquea señales
                // válidas durante la primera hora después de cada restart.
                if (CurrentBar > 0)
                {
                    _barTimes.Clear();
                    DateTime cutoff   = Time[0].AddMinutes(-60);
                    int      lookback = Math.Min(CurrentBar, 200);
                    var      recent   = new List<DateTime>();
                    for (int i = lookback; i >= 0; i--)
                        if (Time[i] >= cutoff) recent.Add(Time[i]);
                    foreach (var t in recent) _barTimes.Enqueue(t);
                    Print($"[STC] LIVE: contadores reiniciados. BarRate={_barTimes.Count} barras/hora.");
                }
            }
            else if (State == State.Terminated)
            {
                _journal?.Dispose();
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
                CerrarBigFlowCsv();
            }
        }

        protected override void OnBarUpdate()
        {
            if (BarsInProgress != 0) return;
            if (CurrentBar < BarsRequiredToTrade) return;
            DrenarPendientes();

            // ── Nube visual ───────────────────────────────────────────────────
            if (ShowCloudInStrategy && _cloud != null && _cloud.TriggerValue > 0)
            {
                Values[0][0]   = _cloud.TriggerValue;
                Values[1][0]   = _cloud.SmoothValue;
                BackBrushes[0] = _cloud.CurrentCloudColor == "Up" ? _cloudUpBrush : _cloudDownBrush;
            }

            // ── Condiciones de mercado: actualizar en TODAS las barras (también
            // históricas) para que los buffers estén calientes al pasar a realtime.
            // ── Apertura de la sesión regular (9:30), en todas las barras ─────
            if (Time[0].Date != _rthDate && Time[0].TimeOfDay >= new TimeSpan(9, 30, 0))
            {
                _rthOpen = Open[0];
                _rthDate = Time[0].Date;
            }

            if (_cloud != null && _cloud.TriggerValue > 0)
                _mkt.Update(Time[0], High[0], Low[0], Close[0], _cloud.TriggerValue, _cloud.SmoothValue);

            // ── Tablero de condiciones ────────────────────────────────────────
            if (ShowDashboard && _cloud != null && _adx != null)
                DibujarTablero();

            // ── Detectar cierre por broker (stop o TP llenó) ─────────────────
            if (_positionOpen && Position.MarketPosition == MarketPosition.Flat)
            {
                FinalizarPosicion(_lastFillReason ?? "BrokerExit");
                return;
            }
            if (_entrySubmitted && !_positionOpen) return;   // esperando fill

            // ── Reset semanal ─────────────────────────────────────────────────
            if (_lastWeeklyReset == DateTime.MinValue ||
                GetISOWeek(Time[0]) != GetISOWeek(_lastWeeklyReset))
            {
                _riskManager.ResetWeekly();
                _lastWeeklyReset = Time[0];
            }

            // ── Reset diario ──────────────────────────────────────────────────
            if (Time[0].Date != _lastDailyReset.Date)
            {
                _priorDayHigh   = _currentDayHigh > 0 ? _currentDayHigh : double.MaxValue;
                _priorDayLow    = _currentDayLow  > 0 ? _currentDayLow  : double.MinValue;
                _currentDayHigh = High[0];
                _currentDayLow  = Low[0];
                _riskManager.ResetDaily();
                _lastDailyReset = Time[0].Date;
            }
            else
            {
                _currentDayHigh = Math.Max(_currentDayHigh, High[0]);
                _currentDayLow  = Math.Min(_currentDayLow,  Low[0]);
            }

            // ── Solo operar en tiempo real ────────────────────────────────────
            // En modo histórico el framework simula fills que nunca llegan al broker,
            // generando log de "entradas" falsas y estado interno inconsistente al
            // hacer la transición a Realtime.
            if (State != State.Realtime) return;

            // ── Tasa de barras (rolling 60 min) ───────────────────────────────
            _barTimes.Enqueue(Time[0]);
            while (_barTimes.Count > 0 && (Time[0] - _barTimes.Peek()).TotalMinutes > 60)
                _barTimes.Dequeue();

            // ── Posición abierta: solo salida por cruce opuesto ──────────────
            if (_positionOpen)
            {
                GestionarPosicionAbierta();
                return;
            }

            // Guardia: la orden de salida se submite antes de que el broker confirme
            // el cierre. Mientras Position no sea Flat, no evaluar nuevas señales para
            // evitar una entrada sin brackets (stop/target) por el solapamiento de órdenes.
            if (Position.MarketPosition != MarketPosition.Flat)
                return;

            // ── Verificar límites diarios ─────────────────────────────────────
            if (!_riskManager.CanTrade())
            {
                _dashSignalStatus = $"⚠ RIESGO  trades={_riskManager.DailyTrades}/{MaxDailyTrades}" +
                                    $"  pérd={_riskManager.ConsecutiveLosses}/{MaxConsecLosses}" +
                                    $"  P&L=${_riskManager.DailyPnL:F0}";
                Print($"[STC-DIAG] Bar={CurrentBar} {Time[0]:HH:mm} BLOQUEADO: límites diarios " +
                      $"trades={_riskManager.DailyTrades}/{MaxDailyTrades} " +
                      $"pérdidas={_riskManager.ConsecutiveLosses}/{MaxConsecLosses} " +
                      $"PnL=${_riskManager.DailyPnL:F0} " +
                      $"pérdidaLím=${-(AccountCapital * _riskManager.MaxDailyLossPct):F0}");
                return;
            }

            // ── Diagnóstico ───────────────────────────────────────────────────
            Print($"[STC-DIAG] Bar={CurrentBar} {Time[0]:HH:mm} " +
                  $"CX↑={_cloud.HasCrossUpSignal} CX↓={_cloud.HasCrossDownSignal} " +
                  $"Touch↑={_cloud.TouchedCloudFromAbove} Touch↓={_cloud.TouchedCloudFromBelow} " +
                  $"BarsEnColor={_cloud.BarsInCurrentColor} Nube={_cloud.CurrentCloudColor}");

            // ── Detectar señal ────────────────────────────────────────────────
            string direction = null;
            string setupType = null;

            if (EnterOnTipo2)
            {
                if      (_cloud.TouchedCloudFromAbove) { direction = "LONG";  setupType = "CloudPullback"; }
                else if (_cloud.TouchedCloudFromBelow) { direction = "SHORT"; setupType = "CloudPullback"; }
            }
            if (direction == null && EnterOnTipo1)
            {
                if      (_cloud.HasCrossUpSignal)   { direction = "LONG";  setupType = "TrendStart"; }
                else if (_cloud.HasCrossDownSignal) { direction = "SHORT"; setupType = "TrendStart"; }
            }

            if (direction == null)
            {
                _dashSignalStatus = "—  sin señal";
                return;
            }

            // Con señal detectada, asumir "pendiente de filtros" hasta que pasen todos
            _dashSignalStatus = $"↓ {direction}  {setupType}  evaluando filtros...";

            // ── Filtro horario ────────────────────────────────────────────────
            if (UseTimeFilter && !EsHorarioCalidad())
            {
                _dashSignalStatus = $"⚠ HORARIO  {Time[0]:HH:mm}  fuera de {HoraInicio/100:D2}:{HoraInicio%100:D2}–{HoraFin/100:D2}:{HoraFin%100:D2}";
                Print($"[STC-DIAG] BLOQUEADO TimeFilter: {direction} {setupType} {Time[0]:HH:mm}");
                return;
            }

            // ── Cooldown ──────────────────────────────────────────────────────
            if (SetupCooldownBars > 0 && CurrentBar - _lastSetupBar < SetupCooldownBars)
            {
                _dashSignalStatus = $"⚠ COOLDOWN  {CurrentBar - _lastSetupBar}/{SetupCooldownBars} barras desde último setup";
                MarcarBloqueo(direction, setupType, "espera (cooldown)");
                Print($"[STC-DIAG] BLOQUEADO Cooldown: {direction} {setupType} " +
                      $"barrasDesdeUltima={CurrentBar - _lastSetupBar} min={SetupCooldownBars}");
                return;
            }

            // ── Filtro ADX (evitar zonas de indecisión) ───────────────────────
            if (UseADXFilter && Math.Round(_adx[0], 1) < ADXMinTrend)
            {
                _dashSignalStatus = $"⚠ ADX={_adx[0]:F1}  <{ADXMinTrend}  (mercado sin tendencia)";
                MarcarBloqueo(direction, setupType, $"ADX {_adx[0]:F1}");
                Print($"[STC-DIAG] BLOQUEADO ADX: {direction} {setupType} " +
                      $"ADX={_adx[0]:F1} < {ADXMinTrend} (indecisión/neutro)");
                return;
            }

            // ── A favor del día: no operar contra el movimiento desde la apertura 9:30 ──
            if (UseDayDirection && _rthDate == Time[0].Date && !double.IsNaN(_rthOpen))
            {
                double atrD  = ATR(14)[0];
                double avance = (direction == "LONG" ? 1 : -1) * (Close[0] - _rthOpen);
                if (avance <= DayDirectionATR * atrD)
                {
                    _dashSignalStatus = $"⚠ DÍA  {direction} contra/sin avance desde apertura {_rthOpen:F2}";
                    MarcarBloqueo(direction, setupType, "contra el día");
                    Print($"[STC-DIAG] BLOQUEADO Día: {direction} {setupType} cierre={Close[0]:F2} apertura9:30={_rthOpen:F2} " +
                          $"avance={avance:F2} <= {DayDirectionATR:F2}×ATR({atrD:F2})");
                    return;
                }
            }

            // ── Filtro de mercado: rango, volatilidad extrema, precio extendido ──
            string razonMkt;
            if (!_mkt.Permite(direction == "LONG", out razonMkt))
            {
                _dashSignalStatus = $"⚠ {razonMkt}";
                MarcarBloqueo(direction, setupType, razonMkt.Split(' ')[0].ToLowerInvariant());
                Print($"[STC-DIAG] BLOQUEADO Mercado: {direction} {setupType} {razonMkt}");
                return;
            }

            // ── Filtro tasa de barras ─────────────────────────────────────────
            if (UseBarRateFilter)
            {
                int bph = _barTimes.Count;
                if (bph < MinBarsPerHour)
                {
                    _dashSignalStatus = $"⚠ BARRATE  {bph} barras/h  <{MinBarsPerHour}  (mercado muerto)";
                    MarcarBloqueo(direction, setupType, "mercado lento");
                    Print($"[STC-DIAG] BLOQUEADO BarRate: {bph} barras/hora < {MinBarsPerHour} (mercado muerto)");
                    return;
                }
                if (bph > MaxBarsPerHour)
                {
                    _dashSignalStatus = $"⚠ BARRATE  {bph} barras/h  >{MaxBarsPerHour}  (mercado caótico)";
                    MarcarBloqueo(direction, setupType, "mercado caótico");
                    Print($"[STC-DIAG] BLOQUEADO BarRate: {bph} barras/hora > {MaxBarsPerHour} (mercado caótico)");
                    return;
                }
            }

            // ── Filtro distancia a S/R del día anterior ───────────────────────
            if (UseSRFilter && _priorDayHigh < double.MaxValue)
            {
                double distH = Math.Abs(Close[0] - _priorDayHigh);
                double distL = Math.Abs(Close[0] - _priorDayLow);
                double minDist = SRDistanceTicks * TickSize;
                if (distH < minDist || distL < minDist)
                {
                    _dashSignalStatus = $"⚠ S/R  PDH={_priorDayHigh:F2}  PDL={_priorDayLow:F2}  dist<{SRDistanceTicks}t";
                    MarcarBloqueo(direction, setupType, "cerca de S/R");
                    Print($"[STC-DIAG] BLOQUEADO S/R: precio cerca de PDH={_priorDayHigh:F2} / PDL={_priorDayLow:F2} " +
                          $"(distancia mín={SRDistanceTicks}t)");
                    return;
                }
            }

            _lastSetupBar = CurrentBar;

            // ── Límite por tipo de setup ──────────────────────────────────────
            if (!_riskManager.CanTrade(setupType))
            {
                _dashSignalStatus = $"⚠ RIESGO  límite tipo {setupType}" +
                                    $"  (sem={_riskManager.WeeklyTrades}/{MaxWeeklyTrades})";
                Print($"[STC-DIAG] BLOQUEADO RiskManager por tipo: {setupType}");
                MarcarBloqueo(direction, setupType, "límite de riesgo");
                return;
            }

            // ── Calcular riesgo ────────────────────────────────────────────────
            double atr14   = ATR(14)[0];
            double tickVal = Instrument.MasterInstrument.PointValue * TickSize;

            // Sizing adaptativo
            if (UseAdaptiveSizing && _riskManager.DailyTrades >= 2)
                _riskManager.AdaptiveSizeFactor = _riskManager.DailyWinRate < AdaptiveSizingThreshold / 100.0
                    ? 0.5 : 1.0;

            var setupInfo = new STASetupResult
            {
                SetupType      = setupType,
                Direction      = direction,
                ElliottContext = ""
            };

            var risk = _riskManager.Calculate(
                setupInfo,
                Close[0],
                direction,
                _cloud.CloudWidth,
                atr14,
                Low[0],
                High[0],
                TickSize,
                tickVal,
                aiRiskAdjustment:  1.0,
                elliottMultiplier: 1.0,
                marketContext:     "Bullish");

            // ── BigFlow: ¿hay un nivel de operaciones grandes antes del TP1? ─
            if (!EvaluarBigFlow(direction, setupType, risk)) return;

            // ── GammaContext: espacio hasta el Techo (largos) / Piso (cortos) ─
            if (!EvaluarGamma(direction, setupType, risk)) return;

            // ── Filtro R:R mínimo ─────────────────────────────────────────────
            if (UseMinRR)
            {
                bool   isLongCheck = direction == "LONG";
                double tp1Dist  = isLongCheck ? risk.Target1Price - Close[0] : Close[0] - risk.Target1Price;
                double stopDist = isLongCheck ? Close[0] - risk.StopPrice    : risk.StopPrice - Close[0];
                double rr       = stopDist > 0 ? tp1Dist / stopDist : 0;
                if (rr < MinRR)
                {
                    _dashSignalStatus = $"⚠ R:R={rr:F2}  <{MinRR}  (ratio insuficiente)";
                    MarcarBloqueo(direction, setupType, $"R:R {rr:F2}");
                    Print($"[STC-DIAG] BLOQUEADO R:R: {direction} {setupType} R:R={rr:F2} < {MinRR}");
                    return;
                }
            }

            _dashSignalStatus = $"✓ {direction}  {setupType}  —  ENTRADA";
            ConsultarIA(direction, setupType, risk);   // solo registro: no retrasa ni bloquea
            EjecutarEntrada(direction, setupType, risk);
        }

        // Texto del tablero para la regla "a favor del día"
        private string DiaResumen()
        {
            if (_rthDate != Time[0].Date || double.IsNaN(_rthOpen)) return "esperando apertura 9:30";
            double atrD = ATR(14)[0];
            double dif  = Close[0] - _rthOpen;
            double marg = DayDirectionATR * atrD;
            string lado = dif > marg ? "solo LARGOS" : dif < -marg ? "solo CORTOS" : "ninguna (cerca de la apertura)";
            return $"apertura {_rthOpen:F2}  ({(dif >= 0 ? "+" : "")}{dif:F2})  → {lado}";
        }

        // ─── ✗ gris junto a la vela: hubo señal pero un filtro la bloqueó ─────
        // No se marca el horario (habría una ✗ en casi cada señal fuera de la ventana).
        private void MarcarBloqueo(string direction, string setupType, string motivo)
        {
            if (!MarcarBloqueadas) return;
            bool   isLong = direction == "LONG";
            string tag    = $"Blq_{CurrentBar}_{direction}";
            double y      = isLong ? Low[0] - TickSize * 8 : High[0] + TickSize * 8;
            Draw.Text(this, tag, false, $"✗ {(setupType == "TrendStart" ? "T1" : "T2")} {motivo}", 0, y, 0,
                      Brushes.Gray, _fuenteMarca, System.Windows.TextAlignment.Center,
                      Brushes.Transparent, Brushes.Transparent, 0);

            // Solo las del día de sesión (empieza 18:00) y las N más recientes
            DateTime dia = Time[0].AddHours(6).Date;
            while (SoloMarcasDelDia && _marcas.Count > 0 && _marcas.Peek().Key < dia)
                RemoveDrawObject(_marcas.Dequeue().Value);
            _marcas.Enqueue(new KeyValuePair<DateTime, string>(dia, tag));
            while (_marcas.Count > Math.Max(1, MaxMarcasVisibles))
                RemoveDrawObject(_marcas.Dequeue().Value);
        }

        // Línea del stop de la operación abierta (inicial o movido a breakeven)
        private void DibujarStop(double precio, string texto, bool isLong)
        {
            Draw.HorizontalLine(this, "STC_SL", precio, Brushes.OrangeRed, DashStyleHelper.Dash, 2);
            Draw.Text(this, "STC_SL_lbl", texto, 0, precio + (isLong ? -TickSize * 2 : TickSize * 2), Brushes.OrangeRed);
        }

        // Opinión de la IA junto a la entrada (la IA solo registra: la entrada se hizo igual)
        private void DibujarOpinionIA(int barra, double y, bool aprobada, double conf, string motivo)
        {
            int bAgo = Math.Max(0, CurrentBar - barra);
            Draw.Text(this, $"IA_{barra}", false,
                      $"{(aprobada ? "✓" : "✗")} IA {conf * 100:F0}%  {STCIA.Corto(motivo, 40)}", bAgo, y, 0,
                      aprobada ? Brushes.SpringGreen : Brushes.Gray, _fuenteMarca, System.Windows.TextAlignment.Center,
                      Brushes.Transparent, Brushes.Transparent, 0);
        }

        // Ejecuta en el contexto de NT8 los dibujos que dejó la consulta IA
        private void DrenarPendientes()
        {
            bool hubo = false;
            Action a;
            while (_pendientes.TryDequeue(out a))
            {
                try { a(); }
                catch (Exception ex) { Print($"[STCFollower] Error al dibujar la opinión IA: {ex.Message}"); }
                hubo = true;
            }
            if (hubo) ForceRefresh();
        }

        // ─── Validación IA en modo solo registro ──────────────────────────────
        // Misma consulta que el indicador SmoothTrendCloud (STCIA): la respuesta
        // llega en segundo plano y se anota; la entrada se ejecuta igual.
        private void ConsultarIA(string direction, string setupType, STARiskParameters risk)
        {
            if (!UseAIValidation) return;
            bool isLong = direction == "LONG";
            int  barra  = CurrentBar;
            double yIA  = isLong ? Low[0] - TickSize * 30 : High[0] + TickSize * 30;
            if (State != State.Realtime)
            {
                // Al recargar: la opinión que dio la IA en vivo, si quedó registrada
                STCIA.Decision dec;
                if (STCIA.BuscarDecision(_iaHist, Time[0], Instrument.FullName, setupType, direction, out dec)
                    && dec.Motivo != "IA no disponible")
                    DibujarOpinionIA(barra, yIA, dec.Aprobada, dec.Conf, dec.Motivo);
                return;
            }
            if (string.IsNullOrWhiteSpace(AIApiKey)) { _iaDash = "✗  falta la API Key"; return; }

            double stopD  = Math.Abs(Close[0] - risk.StopPrice);
            double tp1D   = Math.Abs(risk.Target1Price - Close[0]);
            double smaVol = SMA(Volume, 20)[0];
            double vwap   = _cloud.CurrentVWAP;

            var d = new STCIA.Datos
            {
                Direction   = direction,
                Setup       = setupType,
                Instrument  = Instrument?.FullName ?? "Unknown",
                Open        = Open[0],
                Close       = Close[0],
                High        = High[0],
                Low         = Low[0],
                Trigger     = _cloud.TriggerValue,
                Smooth      = _cloud.SmoothValue,
                CloudTicks  = TickSize > 0 ? _cloud.CloudWidth / TickSize : 0,
                BarsInColor = _cloud.BarsInCurrentColor,
                Rsi         = CurrentBar >= 20 ? RSI(Input, 14, 3)[0] : 50.0,
                AtrTicks    = CurrentBar >= 20 && TickSize > 0 ? ATR(14)[0] / TickSize : 10.0,
                VolRatio    = smaVol > 0 ? Volume[0] / smaVol : 1.0,
                ExtAtr      = _mkt != null ? _mkt.ExtensionATR(isLong) : 0,
                Adx         = _adx != null ? _adx[0] : 0,
                VwapTicks   = TickSize > 0 && vwap > 0 ? (Close[0] - vwap) / TickSize : 0,
                StopTicks   = TickSize > 0 ? stopD / TickSize : 0,
                Tp1R        = stopD > 0 ? tp1D / stopD : TP1Ratio,
                BigFlow     = _bfIA,
                Hora        = Time[0].TimeOfDay,
                PrevHigh    = _cloud.PrevSessionHigh,
                PrevLow     = _cloud.PrevSessionLow,
                PrevClose   = _cloud.PrevSessionClose,
                SesHigh     = _cloud.SessionHigh,
                SesLow      = _cloud.SessionLow,
                Speed       = _mkt != null ? _mkt.SpeedRatio : double.NaN,
                MinConf     = AIMinConfidence,
                Velas       = STCIA.VelasRecientes(Open, High, Low, Close, CurrentBar, TickSize, 8),
                TickSz      = TickSize,
                Gamma       = _gammaConf != null && _gammaConf.Ok ? _gammaConf.Json() : null,
                GammaMarca  = _gammaConf != null ? _gammaConf.Resumen : "",
            };
            double minConf = AIMinConfidence;
            string apiKey  = AIApiKey;
            string ts      = Time[0].ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            string ses     = STCIA.SesionNY(d.Hora);
            string archivo = $"STC_IA_Follower_{DateTime.Today:yyyyMMdd}_v2.csv";   // _v2: con columna gamma
            string corto   = setupType == "TrendStart" ? "T1" : "T2";
            _iaDash = $"…  consultando {corto} {direction}";
            _iaConsultada = true;

            System.Threading.Tasks.Task.Run(async () =>
            {
                bool ok = false; double conf = 0; string why;
                try
                {
                    var r = await STCIA.ValidarAsync(d, minConf, "Claude", apiKey).ConfigureAwait(false);
                    ok = r.Approved; conf = r.Confidence; why = r.Reason;
                    _iaDash = $"{(ok ? "✓" : "✗")}  {corto} {direction} {conf * 100:F0}%  {why}  (solo registro)";
                }
                catch (Exception ex)
                {
                    why = "IA no disponible";
                    _iaDash = "?  IA no disponible";
                    NinjaTrader.Code.Output.Process($"[STCFollower IA] {ex.Message}",
                        NinjaTrader.NinjaScript.PrintTo.OutputTab1);
                }
                STCIA.LogDecision(archivo, ts, d, ok, conf, why, ses);
                if (why != "IA no disponible")
                {
                    bool okC = ok; double confC = conf; string whyC = why;
                    _pendientes.Enqueue(() => DibujarOpinionIA(barra, yIA, okC, confC, whyC));
                    try { TriggerCustomEvent(o => DrenarPendientes(), null); } catch { }
                }
                NinjaTrader.Code.Output.Process(
                    $"[STCFollower IA] {ts} {setupType} {direction}: {(ok ? "APRUEBA" : "RECHAZA")} {conf * 100:F0}% — {why} (entrada ejecutada igual)",
                    NinjaTrader.NinjaScript.PrintTo.OutputTab1);
            });
        }

        // ─── Entrada con brackets nativos NT8 ────────────────────────────────
        // Tres slots: TP1 (2 ctrs, 1:1) + TP2 (2 ctrs, 2:1) + TP3 (resto, 3:1).
        // SetStopLoss + SetProfitTarget se llaman ANTES de EnterLong/Short;
        // NT8 aplica los brackets automáticamente al fill de cada slot.
        private int _topeInstrumento;   // 0 = sin tope propio del instrumento

        private bool EsNQ()
        {
            return string.Equals(Instrument?.MasterInstrument?.Name, "NQ", StringComparison.OrdinalIgnoreCase);
        }

        private void EjecutarEntrada(string direction, string setupType, STARiskParameters risk)
        {
            bool isLong = direction == "LONG";
            int  tp1Qty, tp2Qty, tp3Qty;

            if (UseFixedContracts)
            {
                tp1Qty = _effTp1Qty;
                tp2Qty = _effTp2Qty;
                tp3Qty = _effTp3Qty;
            }
            else
            {
                int total = risk.Contracts;
                if (_topeInstrumento > 0) total = Math.Min(total, _topeInstrumento);
                if (total <= 1)
                {
                    tp1Qty = Math.Max(1, total); tp2Qty = 0; tp3Qty = 0;
                }
                else if (total == 2)
                {
                    tp1Qty = 1; tp2Qty = 1; tp3Qty = 0;
                }
                else
                {
                    int tercio = total / 3;
                    tp1Qty = tercio;
                    tp2Qty = tercio;
                    tp3Qty = total - 2 * tercio;
                }
            }
            string n1       = isLong ? "STC_TP1_Long"  : "STC_TP1_Short";
            string n2       = isLong ? "STC_TP2_Long"  : "STC_TP2_Short";
            string n3       = isLong ? "STC_TP3_Long"  : "STC_TP3_Short";

            // TP3 calculado localmente: misma distancia de stop × TP3Ratio
            double stopDist     = isLong ? (Close[0] - risk.StopPrice) : (risk.StopPrice - Close[0]);
            double target3Price = isLong
                ? Close[0] + stopDist * TP3Ratio
                : Close[0] - stopDist * TP3Ratio;
            target3Price = Math.Round(target3Price / TickSize) * TickSize;

            // Precio límite para CloudPullback (solo aplica cuando UseLimitEntry=true)
            bool   usarLimite = UseLimitEntry && setupType == "CloudPullback";
            double limitPrice = isLong
                ? Close[0] - LimitOffsetTicks * TickSize
                : Close[0] + LimitOffsetTicks * TickSize;

            // Slot TP1
            SetStopLoss   (n1, CalculationMode.Price, risk.StopPrice,    false);
            SetProfitTarget(n1, CalculationMode.Price, risk.Target1Price);
            if (usarLimite) { if (isLong) EnterLongLimit (tp1Qty, limitPrice, n1); else EnterShortLimit(tp1Qty, limitPrice, n1); }
            else            { if (isLong) EnterLong       (tp1Qty, n1);            else EnterShort      (tp1Qty, n1);            }

            // Slot TP2
            if (tp2Qty > 0)
            {
                SetStopLoss   (n2, CalculationMode.Price, risk.StopPrice,    false);
                SetProfitTarget(n2, CalculationMode.Price, risk.Target2Price);
                if (usarLimite) { if (isLong) EnterLongLimit (tp2Qty, limitPrice, n2); else EnterShortLimit(tp2Qty, limitPrice, n2); }
                else            { if (isLong) EnterLong       (tp2Qty, n2);            else EnterShort      (tp2Qty, n2);            }
            }

            // Slot TP3
            if (tp3Qty > 0)
            {
                SetStopLoss   (n3, CalculationMode.Price, risk.StopPrice,  false);
                SetProfitTarget(n3, CalculationMode.Price, target3Price);
                if (usarLimite) { if (isLong) EnterLongLimit (tp3Qty, limitPrice, n3); else EnterShortLimit(tp3Qty, limitPrice, n3); }
                else            { if (isLong) EnterLong       (tp3Qty, n3);            else EnterShort      (tp3Qty, n3);            }
            }

            _actTp1Qty          = tp1Qty;
            _actTp2Qty          = tp2Qty;
            _actTp3Qty          = tp3Qty;
            _entrySubmitted     = true;
            _positionOpen       = false;
            _activeDirection    = direction;
            _activeSetupType    = setupType;
            _activeEntryPrice   = Close[0];
            _activeStopPrice    = risk.StopPrice;
            _activeTarget1      = risk.Target1Price;
            _activeTarget2      = risk.Target2Price;
            _activeTarget3      = target3Price;
            _breakEvenTriggered = false;
            _lastExitPrice      = 0;
            _tp1Hit             = false;
            _tp2Hit             = false;
            _tp3Hit             = false;
            _lastFillReason     = null;
            _entryBar           = CurrentBar;

            _activeRecord = new STATradeRecord
            {
                TimestampEntry           = Time[0],
                Instrument               = Instrument.FullName,
                BarType                  = BarsPeriod.ToString(),
                Direction                = direction,
                SetupType                = setupType,
                EntryPrice               = Close[0],
                Contracts                = tp1Qty + tp2Qty + tp3Qty,
                TriggerLineAtEntry       = _cloud.TriggerValue,
                SmoothLineAtEntry        = _cloud.SmoothValue,
                CloudWidthAtEntry        = _cloud.CloudWidth,
                BarsInCurrentColor       = _cloud.BarsInCurrentColor,
                StopTicks                = risk.StopTicks,
                ConsecutiveLossesAtEntry = _riskManager.ConsecutiveLosses
            };

            // Dibujar señal en chart
            string tag = $"E_{CurrentBar}";
            if (setupType == "TrendStart")
            {
                if (isLong) Draw.TriangleUp  (this, tag, true, 0, Low[0]  - TickSize * 8, Brushes.Lime);
                else        Draw.TriangleDown(this, tag, true, 0, High[0] + TickSize * 8, Brushes.Red);
            }
            else
            {
                if (isLong) Draw.Diamond(this, tag, true, 0, Low[0]  - TickSize * 8, Brushes.Cyan);
                else        Draw.Diamond(this, tag, true, 0, High[0] + TickSize * 8, Brushes.OrangeRed);
            }

            Draw.HorizontalLine(this, "STC_TP1", risk.Target1Price,
                Brushes.Lime, DashStyleHelper.Dash, 2);
            Draw.HorizontalLine(this, "STC_TP2", risk.Target2Price,
                Brushes.DodgerBlue, DashStyleHelper.Dash, 1);
            Draw.HorizontalLine(this, "STC_TP3", target3Price,
                Brushes.Gold, DashStyleHelper.Dash, 1);
            Draw.Text(this, "STC_TP1_lbl", $"TP1 {risk.Target1Price:F2}",
                0, risk.Target1Price + (isLong ? TickSize * 2 : -TickSize * 2), Brushes.Lime);
            Draw.Text(this, "STC_TP2_lbl", $"TP2 {risk.Target2Price:F2}",
                0, risk.Target2Price + (isLong ? TickSize * 2 : -TickSize * 2), Brushes.DodgerBlue);
            Draw.Text(this, "STC_TP3_lbl", $"TP3 {target3Price:F2}",
                0, target3Price + (isLong ? TickSize * 2 : -TickSize * 2), Brushes.Gold);

            // Entrada y stop (el stop se redibuja si pasa a breakeven)
            double stopTk = Math.Abs(Close[0] - risk.StopPrice) / TickSize;
            Draw.HorizontalLine(this, "STC_ENT", Close[0], Brushes.WhiteSmoke, DashStyleHelper.Dot, 1);
            Draw.Text(this, "STC_ENT_lbl", $"ENTRADA {Close[0]:F2}",
                0, Close[0] + (isLong ? TickSize * 2 : -TickSize * 2), Brushes.WhiteSmoke);
            DibujarStop(risk.StopPrice, $"STOP {risk.StopPrice:F2}  (-{stopTk:F0}t)", isLong);

            Print($"[STCFollower] {direction} {setupType} | " +
                  $"Entry={Close[0]:F2} Stop={risk.StopPrice:F2} " +
                  $"TP1={risk.Target1Price:F2} TP2={risk.Target2Price:F2} TP3={target3Price:F2} " +
                  $"Ctrs={tp1Qty + tp2Qty + tp3Qty} (TP1={tp1Qty} TP2={tp2Qty} TP3={tp3Qty})");
        }

        // ─── Gestión: cruce opuesto + breakeven ──────────────────────────────
        // Stops y TPs los gestiona NT8 nativamente via brackets.
        // SetStopLoss en esta función solo mueve el stop existente (una vez, al BE).
        private void GestionarPosicionAbierta()
        {
            bool   isLong = _activeDirection == "LONG";
            string n1     = isLong ? "STC_TP1_Long"  : "STC_TP1_Short";
            string n2     = isLong ? "STC_TP2_Long"  : "STC_TP2_Short";
            string n3     = isLong ? "STC_TP3_Long"  : "STC_TP3_Short";

            // Salida por tiempo (sin progreso en N barras)
            if (UseTimeExit && _entryBar >= 0 && CurrentBar - _entryBar >= MaxBarsInTrade)
            {
                Print($"[STCFollower] SALIDA por tiempo: {MaxBarsInTrade} barras sin resolver la posición");
                CerrarPosicion("TimeExit");
                return;
            }

            // Salida por cruce opuesto (mín 3 barras en trade para evitar falso cruce post-entrada)
            if (CurrentBar - _entryBar >= 3)
            {
                if (isLong  && _cloud.HasCrossDownSignal) { CerrarPosicion("CloudCruce_Opuesto"); return; }
                if (!isLong && _cloud.HasCrossUpSignal)   { CerrarPosicion("CloudCruce_Opuesto"); return; }
            }

            // Breakeven: BreakEvenPoints=0 → activar en TP1; >0 → activar a X puntos de ganancia.
            // En modo TP1: n1 ya cierra ese bar, solo se mueve el stop de n2.
            // En modo puntos: n1 y n2 pueden estar aún abiertos, se mueven ambos.
            if (UseBreakEven && !_breakEvenTriggered)
            {
                bool beAlcanzado = BreakEvenPoints <= 0
                    ? (isLong ? High[0] >= _activeTarget1      : Low[0] <= _activeTarget1)
                    : (isLong ? High[0] >= _activeEntryPrice + BreakEvenPoints
                              : Low[0]  <= _activeEntryPrice - BreakEvenPoints);

                if (beAlcanzado)
                {
                    _breakEvenTriggered = true;
                    double bePrice = _activeEntryPrice
                        + (isLong ? 1 : -1) * BreakEvenLockTicks * TickSize;
                    bePrice = Math.Round(bePrice / TickSize) * TickSize;

                    bool mejora = isLong ? bePrice > _activeStopPrice
                                        : bePrice < _activeStopPrice;
                    if (mejora)
                    {
                        _activeStopPrice = bePrice;
                        DibujarStop(bePrice, $"STOP {bePrice:F2}  (breakeven)", _activeDirection == "LONG");
                        if (BreakEvenPoints > 0)
                            SetStopLoss(n1, CalculationMode.Price, bePrice, false);
                        if (_actTp2Qty > 0) SetStopLoss(n2, CalculationMode.Price, bePrice, false);
                        if (_actTp3Qty > 0) SetStopLoss(n3, CalculationMode.Price, bePrice, false);
                        string modo = BreakEvenPoints <= 0 ? "TP1" : $"{BreakEvenPoints}pts";
                        Print($"[STCFollower] BE activado ({modo}) — stop→{bePrice:F2}");
                    }
                }
            }
        }

        // ─── Cerrar toda la posición (señal opuesta u otras salidas manuales) ─
        private void CerrarPosicion(string razon)
        {
            bool   isLong  = _activeDirection == "LONG";
            string n1      = isLong ? "STC_TP1_Long"  : "STC_TP1_Short";
            string n2      = isLong ? "STC_TP2_Long"  : "STC_TP2_Short";
            string n3      = isLong ? "STC_TP3_Long"  : "STC_TP3_Short";
            string exitSig = "STC_Salida_" + razon;

            // Salir de cada slot abierto explícitamente para garantizar la cancelación
            // de sus brackets. Los slots con 0 contratos (modo 1 o 2 contratos)
            // nunca se enviaron: no se les manda salida.
            if (isLong)
            {
                if (_actTp1Qty > 0) ExitLong(0, exitSig, n1);
                if (_actTp2Qty > 0) ExitLong(0, exitSig, n2);
                if (_actTp3Qty > 0) ExitLong(0, exitSig, n3);
            }
            else
            {
                if (_actTp1Qty > 0) ExitShort(0, exitSig, n1);
                if (_actTp2Qty > 0) ExitShort(0, exitSig, n2);
                if (_actTp3Qty > 0) ExitShort(0, exitSig, n3);
            }

            FinalizarPosicion(razon);
        }

        private void FinalizarPosicion(string razon)
        {
            bool   isLong  = _activeDirection == "LONG";
            double tickVal = Instrument.MasterInstrument.PointValue * TickSize;

            double exitPrice = _lastExitPrice > 0 ? _lastExitPrice : Close[0];
            double pnlTicks  = isLong
                ? (exitPrice - _activeEntryPrice) / TickSize
                : (_activeEntryPrice - exitPrice) / TickSize;
            double pnlUsd = pnlTicks * tickVal * (_activeRecord?.Contracts ?? 1);
            _lastExitPrice = 0;

            _riskManager.RegisterTradeResult(pnlUsd);

            if (_activeRecord != null)
            {
                _activeRecord.TimestampExit = Time[0];
                _activeRecord.ExitPrice     = Close[0];
                _activeRecord.PnlTicks      = pnlTicks;
                _activeRecord.PnlUsd        = pnlUsd;
                _activeRecord.ExitReason    = razon;
                _activeRecord.Tp1Hit        = _tp1Hit;
                _activeRecord.Tp2Hit        = _tp2Hit;
                _activeRecord.Tp3Hit        = _tp3Hit;
                _journal.LogComplete(_activeRecord);
            }

            RemoveDrawObject("STC_TP1");
            RemoveDrawObject("STC_TP2");
            RemoveDrawObject("STC_TP3");
            RemoveDrawObject("STC_TP1_lbl");
            RemoveDrawObject("STC_TP2_lbl");
            RemoveDrawObject("STC_TP3_lbl");
            RemoveDrawObject("STC_ENT");
            RemoveDrawObject("STC_ENT_lbl");
            RemoveDrawObject("STC_SL");
            RemoveDrawObject("STC_SL_lbl");

            Draw.Text(this, $"X_{CurrentBar}", $"[{razon}]", 0,
                isLong ? High[0] + TickSize * 6 : Low[0] - TickSize * 6,
                Brushes.Silver);

            Print($"[STCFollower] SALIDA {razon} | PnL={pnlTicks:F1}t (${pnlUsd:F2})");

            _positionOpen       = false;
            _entrySubmitted     = false;
            _activeRecord       = null;
            _activeDirection    = "";
            _breakEvenTriggered = false;
            _lastFillReason     = null;
            _lastSetupBar       = CurrentBar;  // cooldown reiniciado en salida para evitar reversión inmediata
        }

        // ─── Callbacks de órdenes ─────────────────────────────────────────────
        protected override void OnExecutionUpdate(Execution execution, string executionId,
                                                  double price, int quantity,
                                                  MarketPosition marketPosition,
                                                  string orderId, DateTime time)
        {
            // NinjaTrader puede reproducir ejecuciones históricas de la cuenta (mismos
            // nombres de orden) al reconectar/recargar la estrategia. Sin este guard,
            // fills de días anteriores se registran como trades de hoy, contaminando
            // _riskManager.DailyPnL y el journal (ver guard análogo en OnBarUpdate).
            if (State != State.Realtime) return;

            if (execution?.Order == null ||
                (execution.Order.OrderState != OrderState.Filled &&
                 execution.Order.OrderState != OrderState.PartFilled)) return;

            string name = execution.Order.Name ?? "";
            bool   isSlotName = name == "STC_TP1_Long" || name == "STC_TP1_Short" ||
                                 name == "STC_TP2_Long" || name == "STC_TP2_Short" ||
                                 name == "STC_TP3_Long" || name == "STC_TP3_Short";

            if (!isSlotName)
            {
                // Salida explícita vía CerrarPosicion (nombre "STC_Salida_*") — la razón
                // ya la fija esa función directamente, aquí solo se registra el precio.
                _lastExitPrice = price;
                return;
            }

            bool isLong       = _activeDirection == "LONG";
            bool isEntryFill  = (isLong  && execution.Order.OrderAction == OrderAction.Buy)
                              || (!isLong && execution.Order.OrderAction == OrderAction.SellShort);

            if (isEntryFill)
            {
                // Solo registrar el trade al confirmar fill del broker
                if (!_positionOpen)
                    _riskManager.RegisterTrade(_activeSetupType ?? "CloudPullback");

                _positionOpen     = true;
                _entrySubmitted   = true;
                _activeEntryPrice = price;
                if (_activeRecord != null) _activeRecord.EntryPrice = price;
                return;
            }

            // Fill de cierre de un slot: mismo nombre que la entrada (NT8 reutiliza el
            // Order.Name entre la orden de entrada y sus brackets), pero OrderAction ya
            // no es de apertura. Distinguir stop de target por OrderType.
            _lastExitPrice = price;
            bool isStop = execution.Order.OrderType == OrderType.StopMarket
                       || execution.Order.OrderType == OrderType.StopLimit;

            if (isStop)
            {
                _lastFillReason = "StopLoss";
            }
            else if (name.Contains("TP1")) { _tp1Hit = true; _lastFillReason = "TP1"; }
            else if (name.Contains("TP2")) { _tp2Hit = true; _lastFillReason = "TP2"; }
            else if (name.Contains("TP3")) { _tp3Hit = true; _lastFillReason = "TP3"; }
        }

        protected override void OnOrderUpdate(Order order, double limitPrice,
                                              double stopPrice, int quantity,
                                              int filled, double averageFillPrice,
                                              OrderState orderState, DateTime time,
                                              ErrorCode error, string nativeError)
        {
            if (State != State.Realtime) return;
            if (order == null) return;
            string name = order.Name ?? "";
            if (name != "STC_TP1_Long" && name != "STC_TP1_Short" &&
                name != "STC_TP2_Long" && name != "STC_TP2_Short" &&
                name != "STC_TP3_Long" && name != "STC_TP3_Short") return;

            if (orderState == OrderState.Rejected || orderState == OrderState.Cancelled)
            {
                // Solo resetear estado si es la ORDEN DE ENTRADA rechazada.
                // Órdenes de bracket (stop/target) comparten el mismo nombre y se cancelan
                // automáticamente cuando el lado opuesto se llena — ignorarlas para no
                // corromper el estado interno ni bypassear FinalizarPosicion.
                bool isEntryOrder = order.OrderAction == OrderAction.Buy
                                 || order.OrderAction == OrderAction.SellShort;
                if (!isEntryOrder) return;

                _entrySubmitted = false;
                _positionOpen   = Position.MarketPosition != MarketPosition.Flat;
                Print($"[STCFollower] Orden entrada {orderState}: {nativeError}");
            }
        }

        // ─── Tablero de condiciones ───────────────────────────────────────────
        // ─── BigFlow (GammaContext v1.5) ─────────────────────────────────────
        private void IniciarBigFlow()
        {
            _bf = new STCBigFlowLink();
            if (!_bf.Crear(this, BigFlowLicenseKey, BigFlowConsistentBidAsk,
                           BigFlowMinVolume, BigFlowAggWindowMs, BigFlowExtremeBars, BigFlowExtremeTolTicks))
            {
                _bfDash = $"✗  no disponible: {_bf.Error}";
                Print($"[STC-BF] BigFlow no disponible: {_bf.Error} — la estrategia sigue SIN este filtro.");
                return;
            }
            _bfDash = UseBigFlowRoomFilter ? "✓  activo" : "—  solo registro";
            if (Bars != null && !Bars.IsTickReplay)
                Print("[STC-BF] ⚠ Tick Replay desactivado: BigFlow no tendrá datos en las barras históricas " +
                      "(actívalo en la serie de datos para backtest o para precargar el chart).");

            if (BigFlowLogCsv)
            {
                try
                {
                    string dir = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "STC_BigFlow");
                    Directory.CreateDirectory(dir);
                    string inst = (Instrument?.FullName ?? "NA").Replace(' ', '_');
                    _bfCsvBase  = Path.Combine(dir, $"STC_BF_{inst}_{DateTime.Now:yyyyMMdd_HHmmss}_{GetHashCode():X}");
                    _bfCsv      = new StreamWriter(_bfCsvBase + "_signals.csv", false);
                    _bfCsv.WriteLine("time,bar,state,direction,setup,close,stop,tp1,tp2,support,resistance,level_against," +
                                     "room_pts,tp1_dist_pts,room_ratio,bubble_dir,bubble_vol,bubble_price,bubble_bar,big_buy,big_sell,blocked,favor_level,favor_ok,blocked_conf");
                }
                catch (Exception ex) { _bfCsv = null; Print($"[STC-BF] No se pudo crear el CSV: {ex.Message}"); }
            }
        }

        /// <summary>true = la señal puede seguir; false = bloqueada por BigFlow.</summary>
        private bool EvaluarBigFlow(string direction, string setupType, STARiskParameters risk)
        {
            _bfIA = "";
            if (_bf == null || !_bf.Ok) return true;
            _bf.Sincronizar();

            bool   isLong  = direction == "LONG";
            double tp1Dist = Math.Abs(risk.Target1Price - Close[0]);
            double lvl     = _bf.NivelEnContra(isLong, Close[0]);
            double room    = double.IsNaN(lvl) ? double.NaN : Math.Abs(lvl - Close[0]);
            double ratio   = double.IsNaN(room) || tp1Dist <= 0 ? double.NaN : room / tp1Dist;
            bool   blocked = UseBigFlowRoomFilter && !double.IsNaN(ratio) && ratio < BigFlowRoomFactor;

            // Confirmación: nivel BigFlow a favor dentro/cerca de la nube
            double top   = Math.Max(_cloud.TriggerValue, _cloud.SmoothValue);
            double bot   = Math.Min(_cloud.TriggerValue, _cloud.SmoothValue);
            double atrL  = _mkt.AtrLong > 0 ? _mkt.AtrLong : ATR(14)[0];
            double fav   = _bf.NivelAFavor(isLong, Close[0], top, bot, atrL * BigFlowFavorATR);
            bool   favOk = !double.IsNaN(fav);
            bool   blockedConf = !blocked && BigFlowRequireFavor && !favOk;

            if (_bfCsv != null)
            {
                var c = CultureInfo.InvariantCulture;
                _bfCsv.WriteLine(string.Join(",",
                    Time[0].ToString("yyyy-MM-dd HH:mm:ss", c), CurrentBar.ToString(c), State.ToString(),
                    direction, setupType,
                    STCBigFlowLink.F(Close[0]), STCBigFlowLink.F(risk.StopPrice),
                    STCBigFlowLink.F(risk.Target1Price), STCBigFlowLink.F(risk.Target2Price),
                    STCBigFlowLink.F(_bf.Soporte), STCBigFlowLink.F(_bf.Resistencia), STCBigFlowLink.F(lvl),
                    STCBigFlowLink.F(room), STCBigFlowLink.F(tp1Dist), STCBigFlowLink.F(ratio),
                    STCBigFlowLink.F(_bf.BurbujaDir), STCBigFlowLink.F(_bf.BurbujaVol),
                    STCBigFlowLink.F(_bf.BurbujaPrecio), STCBigFlowLink.F(_bf.BurbujaBarra),
                    STCBigFlowLink.F(_bf.CompraGrande), STCBigFlowLink.F(_bf.VentaGrande),
                    blocked ? "1" : "0",
                    STCBigFlowLink.F(fav), favOk ? "1" : "0", blockedConf ? "1" : "0"));
                _bfCsv.Flush();
            }

            var    ic    = CultureInfo.InvariantCulture;
            _bfIA = (double.IsNaN(lvl) ? "sin nivel en contra"
                        : (isLong ? "res=" : "sop=") + lvl.ToString("F2", ic) + " espacio=" + room.ToString("F2", ic) +
                          " (" + ratio.ToString("F2", ic) + "R)") +
                    (favOk ? "  BF✓ " + (isLong ? "sop=" : "res=") + fav.ToString("F2", ic) : "  sin confirmación");
            string nivel = double.IsNaN(lvl) ? "sin nivel en contra" : $"{(isLong ? "R" : "S")}={lvl:F2} espacio={room:F2} ({ratio:F2}×TP1)";
            string conf  = favOk ? $"  BF✓ {(isLong ? "S" : "R")}={fav:F2} en la nube" : "  sin confirmación";
            _bfDash = (UseBigFlowRoomFilter ? (blocked || blockedConf ? "✗  " : "✓  ") : "—  ") + nivel + conf;

            if (blockedConf)
            {
                _dashSignalStatus = $"⚠ BIGFLOW  sin nivel a favor en la nube";
                MarcarBloqueo(direction, setupType, "BigFlow sin apoyo");
                Print($"[STC-DIAG] BLOQUEADO BigFlow: {direction} {setupType} sin nivel a favor a ≤{BigFlowFavorATR:F2} ATR de la nube");
                return false;
            }
            if (!blocked)
            {
                if (favOk)
                    Draw.Text(this, $"BFok_{CurrentBar}", "BF✓", 0,
                              isLong ? Low[0] - TickSize * 14 : High[0] + TickSize * 14, Brushes.Gold);
                return true;
            }

            _dashSignalStatus = $"⚠ BIGFLOW  {nivel}  <{BigFlowRoomFactor:F2}×TP1";
            MarcarBloqueo(direction, setupType, "BigFlow cerca");
            Print($"[STC-DIAG] BLOQUEADO BigFlow: {direction} {setupType} {nivel} < {BigFlowRoomFactor:F2}×TP1");
            return false;
        }

        // ─── GammaContext: Techo (Call Wall) / Piso (Put Wall) ──────────────────
        // Solo en tiempo real: el GEX Panel no tiene historial, así que en barras
        // históricas los niveles serían los de ahora y no los de ese momento.
        // Registra cada señal en STC_Gamma_Follower_yyyyMMdd.csv; el filtro está
        // apagado por defecto hasta tener datos para validarlo.
        /// <summary>true = la señal puede seguir; false = bloqueada por falta de espacio hasta la pared.</summary>
        private bool EvaluarGamma(string direction, string setupType, STARiskParameters risk)
        {
            _gammaConf = null;
            if (_gex == null || State != State.Realtime) return true;
            STCGexFoto g = _gex.Actualizar(ChartControl);
            bool   isLong   = direction == "LONG";
            double close    = Close[0];
            double stopD    = Math.Abs(close - risk.StopPrice);
            double pared    = isLong ? g.Techo : g.Piso;                       // pared delante
            double room     = double.IsNaN(pared) ? double.NaN : (isLong ? pared - close : close - pared);
            double roomR    = double.IsNaN(room) || stopD <= 0 ? double.NaN : room / stopD;
            // room < 0: el precio ya pasó la pared → no hay pared delante, no se bloquea
            bool blockRoom = UseGexRoomFilter && g.Ok && !double.IsNaN(roomR) && room >= 0 && roomR < GexMinRoomR;

            STCGammaConf c = STCGexNiveles.Evaluar(g, isLong, close, GexFlipPts, GexEspacioPts);
            _gammaConf = c;
            bool blockConf = UseGexConfirm && c.Ok && c.Contra > 0;

            var inv = CultureInfo.InvariantCulture;
            STCGexNiveles.LogCsv($"STC_Gamma_Follower_{DateTime.Now:yyyyMMdd}_v2.csv", Time[0], Instrument.FullName, direction, setupType,
                                 close, stopD, c, blockRoom || blockConf,
                                 (UseAIValidation ? "ia" : "sin_ia") + "|paredR=" + (double.IsNaN(roomR) ? "" : roomR.ToString("F2", inv)) +
                                 (blockRoom ? "|bloq_pared" : "") + (blockConf ? "|bloq_conf" : ""));

            if (blockRoom)
            {
                _dashSignalStatus = $"⚠ GAMMA  {(isLong ? "Techo" : "Piso")} a {room:F1} pts ({roomR:F2}R) < {GexMinRoomR:F1}R";
                MarcarBloqueo(direction, setupType, isLong ? "Techo cerca" : "Piso cerca");
                Print($"[STC-DIAG] BLOQUEADO Gamma: {direction} {setupType} {(isLong ? "Techo" : "Piso")}={pared:F2} espacio={room:F1} pts ({roomR:F2}R) < {GexMinRoomR:F1}R");
                return false;
            }
            if (blockConf)
            {
                _dashSignalStatus = $"⚠ GAMMA  {c.Contra} regla(s) en contra";
                MarcarBloqueo(direction, setupType, "gamma en contra");
                Print($"[STC-DIAG] BLOQUEADO Gamma: {direction} {setupType} {c.Resumen}");
                return false;
            }
            if (GexDrawOnChart && c.Ok)
                Draw.Text(this, $"GXok_{CurrentBar}", c.Marca, 0,
                          isLong ? Low[0] - TickSize * 22 : High[0] + TickSize * 22,
                          c.Contra == 0 ? Brushes.DeepSkyBlue : Brushes.OrangeRed);
            if (c.Ok) Print($"[STC-GEX] {Time[0]:HH:mm:ss} {direction} {setupType}: {c.Resumen}");
            return true;
        }

        // Al terminar (backtest o al deshabilitar): trades reales del run para cruzarlos con las señales.
        private void CerrarBigFlowCsv()
        {
            if (_bfCsv == null) return;
            try
            {
                _bfCsv.Dispose();
                _bfCsv = null;
                using (var w = new StreamWriter(_bfCsvBase + "_trades.csv", false))
                {
                    var c = CultureInfo.InvariantCulture;
                    w.WriteLine("entry_time,exit_time,entry_name,exit_name,direction,qty,entry_price,exit_price,profit_points,profit_currency");
                    foreach (Trade t in SystemPerformance.AllTrades)
                        w.WriteLine(string.Join(",",
                            t.Entry.Time.ToString("yyyy-MM-dd HH:mm:ss", c), t.Exit.Time.ToString("yyyy-MM-dd HH:mm:ss", c),
                            t.Entry.Name, t.Exit.Name, t.Entry.MarketPosition.ToString(), t.Quantity.ToString(c),
                            t.Entry.Price.ToString(c), t.Exit.Price.ToString(c),
                            t.ProfitPoints.ToString(c), t.ProfitCurrency.ToString(c)));
                }
                Print($"[STC-BF] CSV guardados: {_bfCsvBase}_signals.csv / _trades.csv");
            }
            catch (Exception ex) { Print($"[STC-BF] Error cerrando CSV: {ex.Message}"); }
        }

        private void DibujarTablero()
        {
            if (_panel == null) return;
            if (State == State.Historical && CurrentBar < Bars.Count - 2) return;   // solo lo reciente

            // Señal detectada esta barra
            string senal = "sin señal";
            if      (EnterOnTipo2 && _cloud.TouchedCloudFromAbove) senal = "CloudPullback  LONG ↑";
            else if (EnterOnTipo2 && _cloud.TouchedCloudFromBelow) senal = "CloudPullback  SHORT ↓";
            else if (EnterOnTipo1 && _cloud.HasCrossUpSignal)      senal = "TrendStart  LONG ↑";
            else if (EnterOnTipo1 && _cloud.HasCrossDownSignal)    senal = "TrendStart  SHORT ↓";

            bool   riskOk = _riskManager.CanTrade();
            string estado = _dashSignalStatus ?? "";
            STCEstado eEstado = STCPanel.Prefijo(ref estado);

            // Insignia de la cabecera: qué está haciendo la estrategia ahora
            string    insig;  STCEstado eInsig;
            if (State != State.Realtime)        { insig = "HISTÓRICO";   eInsig = STCEstado.Neutro; }
            else if (_positionOpen)              { insig = "EN POSICIÓN"; eInsig = STCEstado.Info; }
            else if (!riskOk)                    { insig = "DETENIDO";    eInsig = STCEstado.Bloqueo; }
            else if (eEstado == STCEstado.Ok)    { insig = "ENTRADA";     eInsig = STCEstado.Ok; }
            else if (eEstado == STCEstado.Alerta){ insig = "BLOQUEADO";   eInsig = STCEstado.Alerta; }
            else                                 { insig = "ESPERANDO";   eInsig = STCEstado.Neutro; }

            string inst = Instrument?.MasterInstrument?.Name ?? "";
            _panel.Empezar($"STCFollower  ·  {inst}", insig, eInsig);

            // Señal y estado
            _panel.Fila("Señal", senal, senal == "sin señal" ? STCEstado.Neutro : STCEstado.Info);
            _panel.Fila("Estado", estado.Length > 0 ? estado : "—", eEstado == STCEstado.Info ? STCEstado.Neutro : eEstado);
            _panel.Separador();

            // Filtros
            bool timeOk = !UseTimeFilter || EsHorarioCalidad();
            _panel.Fila("Horario", UseTimeFilter
                    ? $"{Time[0]:HH:mm}   (opera {HoraInicio / 100:D2}:{HoraInicio % 100:D2}–{HoraFin / 100:D2}:{HoraFin % 100:D2})"
                    : "sin filtro", UseTimeFilter ? (timeOk ? STCEstado.Ok : STCEstado.Bloqueo) : STCEstado.Neutro);

            double adxVal = _adx[0];
            bool   adxOk  = !UseADXFilter || Math.Round(adxVal, 1) >= ADXMinTrend;
            _panel.Fila("ADX", UseADXFilter ? $"{adxVal:F1}   (mín {ADXMinTrend})" : $"{adxVal:F1}   (sin filtro)",
                        UseADXFilter ? (adxOk ? STCEstado.Ok : STCEstado.Bloqueo) : STCEstado.Neutro);

            if (UseRangeFilter || UseVolatilityFilter || UseExtensionFilter)
                _panel.Fila("Mercado", _mkt.Resumen(), _mkt.IsRange || _mkt.IsVolatile ? STCEstado.Bloqueo : STCEstado.Ok);

            if (UseDayDirection)
            {
                string dia = DiaResumen();
                _panel.Fila("Día", dia, dia.Contains("solo") ? STCEstado.Ok
                                     : dia.Contains("ninguna") ? STCEstado.Alerta : STCEstado.Neutro);
            }

            string bf = _bfDash ?? "";
            STCEstado eBf = STCPanel.Prefijo(ref bf);
            _panel.Fila("BigFlow", bf, eBf == STCEstado.Info ? STCEstado.Neutro : eBf);

            if (_gex != null && State != State.Realtime)
                _panel.Fila("Gamma", "se activa en tiempo real (el GEX Panel no tiene historial)", STCEstado.Neutro);
            else if (_gex != null)
            {
                STCGexFoto g = _gex.Actualizar(ChartControl);
                if (g.Ok)
                {
                    double pr = Bars.GetClose(Bars.Count - 1);   // último precio (el tablero se refresca cada 2 s)
                    Func<double, string> d = v => double.IsNaN(v) ? "—" : (v - pr >= 0 ? "+" : "−") + Math.Abs(v - pr).ToString("F1", CultureInfo.InvariantCulture);
                    string filtro = UseGexRoomFilter ? $"  ·  filtro ≥{GexMinRoomR:F1}R" : "";
                    bool viejo = g.Antiguedad > 120;
                    _panel.Fila("Gamma", $"Techo {d(g.Techo)}  ·  Piso {d(g.Piso)}  ·  Flip {d(g.Flip)} pts{filtro}", viejo ? STCEstado.Alerta : STCEstado.Info);
                    _panel.Fila("", STCGexNiveles.Frescura(g) + (viejo ? "  ·  ⚠ sin datos nuevos" : ""), viejo ? STCEstado.Alerta : STCEstado.Neutro);
                    bool alc = _cloud != null && _cloud.TriggerValue >= _cloud.SmoothValue;
                    STCGammaConf cf = STCGexNiveles.Evaluar(g, alc, pr, GexFlipPts, GexEspacioPts);
                    _panel.Fila(alc ? "Γ largo" : "Γ corto", cf.Resumen + (UseGexConfirm ? "  ·  exige" : ""),
                                !cf.Ok ? STCEstado.Neutro : cf.Contra == 0 ? STCEstado.Ok : (UseGexConfirm ? STCEstado.Bloqueo : STCEstado.Alerta));
                }
                else
                    _panel.Fila("Gamma", g.Error ?? "sin datos", STCEstado.Neutro);
            }

            if (UseAIValidation)
            {
                // Antes de la primera consulta el texto inicial decía "desactivada" aunque estuviera encendida
                string ia = _iaDash ?? "";
                if (!_iaConsultada)
                    ia = string.IsNullOrWhiteSpace(AIApiKey) ? "✗  encendida, pero falta la API Key"
                       : $"✓  encendida (Claude, ≥{AIMinConfidence * 100:F0}%, solo registro) · esperando señal";
                STCEstado eIa = STCPanel.Prefijo(ref ia);
                _panel.Fila("IA", ia, eIa == STCEstado.Info ? STCEstado.Neutro : eIa);
            }
            else
                _panel.Fila("IA", "apagada (grupo 11. Validación IA)", STCEstado.Neutro);

            int  desde  = CurrentBar - _lastSetupBar;
            bool coolOk = SetupCooldownBars == 0 || desde >= SetupCooldownBars;
            if (SetupCooldownBars > 0)
                _panel.Fila("Cooldown", coolOk ? "listo" : $"{desde}/{SetupCooldownBars} barras",
                            coolOk ? STCEstado.Ok : STCEstado.Alerta);
            _panel.Separador();

            // Riesgo y posición
            int winRate = _riskManager.DailyTrades > 0 ? (int)Math.Round(_riskManager.DailyWinRate * 100) : 0;
            _panel.Fila("Hoy", $"{_riskManager.DailyTrades}/{MaxDailyTrades} trades   ·   P&L ${_riskManager.DailyPnL:F0}   ·   acierto {winRate}%",
                        riskOk ? (_riskManager.DailyPnL >= 0 ? STCEstado.Ok : STCEstado.Alerta) : STCEstado.Bloqueo);
            _panel.Fila("Semana", $"{_riskManager.WeeklyTrades}/{MaxWeeklyTrades} trades", STCEstado.Neutro);

            if (_positionOpen && Position.MarketPosition != MarketPosition.Flat)
            {
                double pnl = Position.GetUnrealizedProfitLoss(PerformanceUnit.Currency, Close[0]);
                _panel.Fila("Posición", $"{_activeDirection} {Position.Quantity}c @ {_activeEntryPrice:F2}   ·   stop {_activeStopPrice:F2}   ·   ${pnl:F0}",
                            pnl >= 0 ? STCEstado.Ok : STCEstado.Bloqueo);
            }
            else
                _panel.Fila("Posición", "sin posición", STCEstado.Neutro);

            _panel.Publicar();
        }

        // Dibuja las líneas de la nube (base) y encima el tablero
        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            base.OnRender(chartControl, chartScale);
            // Tablero en vivo: con Calculate.OnBarClose solo se redibujaba al cerrar cada barra
            // (en Range lento podía quedarse minutos mostrando lo de la última barra).
            if (ShowDashboard && _panel != null && State == State.Realtime && (DateTime.UtcNow - _ultTablero).TotalSeconds >= 2)
            {
                _ultTablero = DateTime.UtcNow;
                TriggerCustomEvent(o => { if (_cloud != null && _adx != null && CurrentBar >= BarsRequiredToTrade) DibujarTablero(); }, null);
            }
            if (_gex != null && GexDrawOnChart)
            {
                try
                {
                    STCGexFoto f = _gex.Actualizar(chartControl);
                    int ult = Bars.Count - 1;
                    if (ult >= 0 && f.Ok)
                        _gex.Dibujar(RenderTarget, chartControl, chartScale, ChartPanel, f, Bars.GetClose(ult),
                                              chartControl.GetXByBarIndex(ChartBars, ult), true, true);
                }
                catch { }
            }
            if (ShowDashboard && _panel != null)
                _panel.Render(RenderTarget, chartControl, ChartPanel);
        }

        // ─── Helper horario ───────────────────────────────────────────────────
        private static int GetISOWeek(DateTime dt)
        {
            var day = System.Globalization.CultureInfo.InvariantCulture.Calendar
                .GetWeekOfYear(dt, System.Globalization.CalendarWeekRule.FirstFourDayWeek,
                               DayOfWeek.Monday);
            return dt.Year * 100 + day;
        }

        private TimeSpan HHMM(int hhmm) => new TimeSpan(hhmm / 100, hhmm % 100, 0);

        private bool EsHorarioCalidad()
        {
            var h = Time[0].TimeOfDay;
            return h >= HHMM(HoraInicio) && h <= HHMM(HoraFin);
        }

        // ─── Parámetros editables ─────────────────────────────────────────────

        // 1. Nube
        [NinjaScriptProperty, Range(1, 200)]
        [Display(Name = "Período TriggerLine", Order = 1, GroupName = "1. Nube")]
        public int TriggerPeriod { get; set; }

        [NinjaScriptProperty, Range(1, 200)]
        [Display(Name = "Período SmoothTrendLine", Order = 2, GroupName = "1. Nube")]
        public int SmoothPeriod { get; set; }

        [NinjaScriptProperty, Range(1, 50)]
        [Display(Name = "Barras mínimas en tendencia (Tipo 2)", Order = 3, GroupName = "1. Nube")]
        public int MinTrendBarsForPullback { get; set; }

        // 2. Señales
        [NinjaScriptProperty]
        [Display(Name = "Operar cruces (Tipo 1 — TrendStart)", Order = 1, GroupName = "2. Señales")]
        public bool EnterOnTipo1 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Operar toques de nube (Tipo 2 — CloudPullback)", Order = 2, GroupName = "2. Señales")]
        public bool EnterOnTipo2 { get; set; }

        // 3. Riesgo
        [NinjaScriptProperty, Range(1000, 10_000_000)]
        [Display(Name = "Capital de cuenta ($)", Order = 1, GroupName = "3. Riesgo")]
        public double AccountCapital { get; set; }

        [NinjaScriptProperty, Range(0.001, 0.05)]
        [Display(Name = "% riesgo por trade", Order = 2, GroupName = "3. Riesgo")]
        public double RiskPctPerTrade { get; set; }

        [NinjaScriptProperty, Range(1, 20)]
        [Display(Name = "Máximo de contratos", Order = 3, GroupName = "3. Riesgo")]
        public int MaxContracts { get; set; }

        [NinjaScriptProperty, Range(0.5, 5.0)]
        [Display(Name = "Multiplicador stop × ancho de nube (Tipo 1)", Order = 4, GroupName = "3. Riesgo")]
        public double StopCloudMultiplier { get; set; }

        [NinjaScriptProperty, Range(1, 20)]
        [Display(Name = "Buffer stop en ticks (Tipo 2)", Order = 5, GroupName = "3. Riesgo")]
        public int StopBufferTicks { get; set; }

        [NinjaScriptProperty, Range(0.5, 5.0)]
        [Display(Name = "Multiplicador ATR (piso de stop)", Order = 6, GroupName = "3. Riesgo")]
        public double StopATRMultiplier { get; set; }

        [NinjaScriptProperty, Range(1, 50)]
        [Display(Name = "Mínimo de ticks de stop", Order = 7, GroupName = "3. Riesgo")]
        public int MinStopTicks { get; set; }

        [NinjaScriptProperty, Range(1.0, 10.0)]
        [Display(Name = "Ratio TP1 (múltiplo de riesgo)", Order = 8, GroupName = "3. Riesgo")]
        public double TP1Ratio { get; set; }

        [NinjaScriptProperty, Range(1.0, 20.0)]
        [Display(Name = "Ratio TP2 (múltiplo de riesgo)", Order = 9, GroupName = "3. Riesgo")]
        public double TP2Ratio { get; set; }

        [NinjaScriptProperty, Range(1.0, 20.0)]
        [Display(Name = "Ratio TP3 (múltiplo de riesgo)", Order = 10, GroupName = "3. Riesgo")]
        public double TP3Ratio { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Usar contratos fijos (ignorar % riesgo)", Order = 11, GroupName = "3. Riesgo")]
        public bool UseFixedContracts { get; set; }

        [Range(1, 20)]
        [Display(Name = "Contratos fijos por entrada (obsoleto)", Order = 12, GroupName = "3. Riesgo")]
        public int FixedContracts { get; set; }

        [NinjaScriptProperty, Range(1, 20)]
        [Display(Name = "Contratos en TP1", Order = 13, GroupName = "3. Riesgo",
                 Description = "Contratos que salen en el primer objetivo. Solo aplica con 'Usar contratos fijos' activo.")]
        public int ContratoTP1 { get; set; }

        [NinjaScriptProperty, Range(0, 20)]
        [Display(Name = "Contratos en TP2", Order = 14, GroupName = "3. Riesgo",
                 Description = "Contratos que salen en el segundo objetivo. 0 = sin slot TP2 (operar con 1 contrato).")]
        public int ContratoTP2 { get; set; }

        [NinjaScriptProperty, Range(0, 20)]
        [Display(Name = "Contratos en TP3", Order = 15, GroupName = "3. Riesgo",
                 Description = "Contratos que salen en el tercer objetivo. 0 = sin slot TP3 (operar con 1 o 2 contratos).")]
        public int ContratoTP3 { get; set; }

        [Range(0, 20)]
        [Display(Name = "Máx. contratos en NQ (mini)", Order = 16, GroupName = "3. Riesgo",
                 Description = "Solo aplica si el gráfico es NQ. Recorta TP3, luego TP2, dejando TP1. 0 = sin tope (usa la configuración normal). MNQ no se ve afectado.")]
        public int MaxContratosNQ { get; set; }

        // 4. Breakeven
        [NinjaScriptProperty]
        [Display(Name = "Activar breakeven automático", Order = 1, GroupName = "4. Breakeven")]
        public bool UseBreakEven { get; set; }

        [NinjaScriptProperty, Range(0.0, 500.0)]
        [Display(Name = "Puntos para activar BE (0 = en TP1)", Order = 2, GroupName = "4. Breakeven",
                 Description = "0 = mover stop a BE cuando el precio alcanza TP1. Cualquier valor positivo = activar a esos puntos de ganancia desde la entrada.")]
        public double BreakEvenPoints { get; set; }

        [NinjaScriptProperty, Range(0, 50)]
        [Display(Name = "Ticks de lock-in en BE (0 = entrada exacta)", Order = 3, GroupName = "4. Breakeven",
                 Description = "Ticks adicionales sobre la entrada al mover el stop. 0 = breakeven puro.")]
        public int BreakEvenLockTicks { get; set; }

        // 5. Límites diarios
        [NinjaScriptProperty, Range(0.001, 0.20)]
        [Display(Name = "Pérdida diaria máxima (%)", Order = 1, GroupName = "5. Límites diarios",
                 Description = "Detiene el trading cuando la pérdida del día supera este % del capital. Ej: 0.05 = 5%")]
        public double MaxDailyLossPct { get; set; }

        [NinjaScriptProperty, Range(1, 50)]
        [Display(Name = "Trades máximos por día", Order = 2, GroupName = "5. Límites diarios")]
        public int MaxDailyTrades { get; set; }

        [NinjaScriptProperty, Range(1, 20)]
        [Display(Name = "Pérdidas consecutivas máximas", Order = 3, GroupName = "5. Límites diarios")]
        public int MaxConsecLosses { get; set; }

        [NinjaScriptProperty, Range(1, 200)]
        [Display(Name = "Trades máximos por semana", Order = 4, GroupName = "5. Límites diarios")]
        public int MaxWeeklyTrades { get; set; }

        [NinjaScriptProperty, Range(0.01, 0.30)]
        [Display(Name = "Pérdida semanal máxima (%)", Order = 5, GroupName = "5. Límites diarios",
                 Description = "Detiene el trading cuando la pérdida semanal supera este % del capital.")]
        public double MaxWeeklyLossPct { get; set; }

        [Range(0, 0.30)]
        [Display(Name = "Pérdida diaria máxima en NQ (%)", Order = 6, GroupName = "5. Límites diarios",
                 Description = "Reemplaza la pérdida diaria máxima solo cuando el gráfico es NQ. 0 = usar la normal. MNQ no se ve afectado.")]
        public double MaxDailyLossPctNQ { get; set; }

        [Range(0, 0.30)]
        [Display(Name = "Pérdida semanal máxima en NQ (%)", Order = 7, GroupName = "5. Límites diarios",
                 Description = "Reemplaza la pérdida semanal máxima solo cuando el gráfico es NQ. 0 = usar la normal.")]
        public double MaxWeeklyLossPctNQ { get; set; }

        // 8. Entrada y calidad
        [NinjaScriptProperty]
        [Display(Name = "Entrada con orden límite en CloudPullback", Order = 1, GroupName = "8. Entrada y calidad",
                 Description = "Usa orden límite en lugar de mercado para CloudPullback. Busca mejor precio pero puede no llenar.")]
        public bool UseLimitEntry { get; set; }

        [NinjaScriptProperty, Range(0, 20)]
        [Display(Name = "Offset de la orden límite (ticks)", Order = 2, GroupName = "8. Entrada y calidad",
                 Description = "Ticks por debajo del cierre (LONG) o encima (SHORT) para el precio límite.")]
        public int LimitOffsetTicks { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro R:R mínimo", Order = 3, GroupName = "8. Entrada y calidad")]
        public bool UseMinRR { get; set; }

        [NinjaScriptProperty, Range(0.5, 5.0)]
        [Display(Name = "R:R mínimo requerido (vs TP1)", Order = 4, GroupName = "8. Entrada y calidad",
                 Description = "Distancia al TP1 dividida entre distancia al stop. Ej: 1.5 = TP1 debe estar a 1.5× el riesgo.")]
        public double MinRR { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Salida por tiempo", Order = 5, GroupName = "8. Entrada y calidad")]
        public bool UseTimeExit { get; set; }

        [NinjaScriptProperty, Range(1, 100)]
        [Display(Name = "Barras máximas en posición", Order = 6, GroupName = "8. Entrada y calidad",
                 Description = "Cierra la posición si lleva este número de barras sin resolver.")]
        public int MaxBarsInTrade { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro distancia a S/R día anterior", Order = 7, GroupName = "8. Entrada y calidad",
                 Description = "Evita entrar cuando el precio está cerca del High o Low del día anterior.")]
        public bool UseSRFilter { get; set; }

        [NinjaScriptProperty, Range(1, 100)]
        [Display(Name = "Distancia mínima a S/R (ticks)", Order = 8, GroupName = "8. Entrada y calidad")]
        public int SRDistanceTicks { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro tasa de barras (mercado muerto/caótico)", Order = 9, GroupName = "8. Entrada y calidad")]
        public bool UseBarRateFilter { get; set; }

        [NinjaScriptProperty, Range(1, 60)]
        [Display(Name = "Barras/hora mínimas", Order = 10, GroupName = "8. Entrada y calidad",
                 Description = "Por debajo = mercado muerto. No opera.")]
        public int MinBarsPerHour { get; set; }

        [NinjaScriptProperty, Range(10, 700)]
        [Display(Name = "Barras/hora máximas", Order = 11, GroupName = "8. Entrada y calidad",
                 Description = "Por encima = mercado caótico. No opera.")]
        public int MaxBarsPerHour { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Sizing adaptativo (reduce contratos si WR < umbral)", Order = 12, GroupName = "8. Entrada y calidad")]
        public bool UseAdaptiveSizing { get; set; }

        [NinjaScriptProperty, Range(10, 80)]
        [Display(Name = "Umbral de win rate para reducir tamaño (%)", Order = 13, GroupName = "8. Entrada y calidad",
                 Description = "Si el win rate del día cae bajo este %, los contratos se reducen a la mitad.")]
        public int AdaptiveSizingThreshold { get; set; }

        // 6. Sesión
        [NinjaScriptProperty]
        [Display(Name = "Filtro horario — solo operar en ventana definida",
                 Order = 1, GroupName = "6. Sesión")]
        public bool UseTimeFilter { get; set; }

        [NinjaScriptProperty, Range(0, 2359)]
        [Display(Name = "Hora inicio (HHMM, ej: 1000 = 10:00)",
                 Order = 2, GroupName = "6. Sesión",
                 Description = "Inicio de la ventana horaria permitida. Formato HHMM.")]
        public int HoraInicio { get; set; }

        [NinjaScriptProperty, Range(0, 2359)]
        [Display(Name = "Hora fin (HHMM, ej: 1530 = 15:30)",
                 Order = 3, GroupName = "6. Sesión",
                 Description = "Fin de la ventana horaria permitida. Formato HHMM.")]
        public int HoraFin { get; set; }

        [NinjaScriptProperty, Range(0, 20)]
        [Display(Name = "Cooldown barras tras señal (0 = desactivado)",
                 Order = 4, GroupName = "6. Sesión")]
        public int SetupCooldownBars { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro ADX — evitar zonas de indecisión",
                 Order = 5, GroupName = "6. Sesión",
                 Description = "Si está activo, solo opera cuando el ADX supera el mínimo configurado.")]
        public bool UseADXFilter { get; set; }

        [NinjaScriptProperty, Range(2, 100)]
        [Display(Name = "ADX — período de cálculo",
                 Order = 6, GroupName = "6. Sesión")]
        public int ADXPeriod { get; set; }

        [NinjaScriptProperty, Range(5, 60)]
        [Display(Name = "ADX — valor mínimo para operar",
                 Order = 7, GroupName = "6. Sesión",
                 Description = "ADX < este valor = mercado sin tendencia definida. Recomendado: 20–25.")]
        public int ADXMinTrend { get; set; }

        // 9. Condiciones de mercado
        [NinjaScriptProperty]
        [Display(Name = "Filtro de rango (Choppiness + whipsaw de nube)", Order = 1, GroupName = "9. Condiciones de mercado",
                 Description = "No opera si el Choppiness Index(14) supera el máximo o la nube cambió de color demasiadas veces en las últimas 30 barras.")]
        public bool UseRangeFilter { get; set; }

        [NinjaScriptProperty, Range(40.0, 100.0)]
        [Display(Name = "Choppiness máximo", Order = 2, GroupName = "9. Condiciones de mercado",
                 Description = "Por encima = rango. Clásico 61.8; subir a 65–70 si bloquea demasiado.")]
        public double ChopMax { get; set; }

        [NinjaScriptProperty, Range(1, 30)]
        [Display(Name = "Cambios de nube máx. (30 barras)", Order = 3, GroupName = "9. Condiciones de mercado",
                 Description = "Más cambios de color que este valor en las últimas 30 barras = whipsaw.")]
        public int MaxCloudFlips { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro de volatilidad extrema", Order = 4, GroupName = "9. Condiciones de mercado",
                 Description = "No opera durante spikes: ATR(5)/ATR(50) o velocidad de formación de barras 5 vs 50 (barras Range).")]
        public bool UseVolatilityFilter { get; set; }

        [NinjaScriptProperty, Range(1.2, 20.0)]
        [Display(Name = "Ratio máximo de volatilidad", Order = 5, GroupName = "9. Condiciones de mercado",
                 Description = "Ej: 3.0 = bloquear si las últimas 5 barras son 3× más amplias o 3× más rápidas que el promedio de 50.")]
        public double VolSpikeMax { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro precio alejado de la nube", Order = 6, GroupName = "9. Condiciones de mercado",
                 Description = "No opera si el cierre está demasiado lejos del borde de la nube en la dirección de la señal.")]
        public bool UseExtensionFilter { get; set; }

        [NinjaScriptProperty, Range(0.1, 20.0)]
        [Display(Name = "Extensión máxima (× ATR)", Order = 7, GroupName = "9. Condiciones de mercado",
                 Description = "Distancia cierre ↔ borde de la nube en múltiplos del ATR(50). En Range bars 1 ATR ≈ 1 barra.")]
        public double MaxExtensionATR { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Solo a favor del día", Order = 8, GroupName = "9. Condiciones de mercado",
                 Description = "Largos solo si el precio está por encima de la apertura de las 9:30; cortos solo por debajo.")]
        public bool UseDayDirection { get; set; }

        [NinjaScriptProperty, Range(0.0, 10.0)]
        [Display(Name = "Margen a favor del día (× ATR14)", Order = 9, GroupName = "9. Condiciones de mercado",
                 Description = "Cuánto debe haber avanzado el precio desde la apertura 9:30 en la dirección de la señal. 0 = basta con estar del lado correcto.")]
        public double DayDirectionATR { get; set; }

        // 10. BigFlow (GammaContext v1.5)
        [NinjaScriptProperty]
        [Display(Name = "Leer BigFlow de GammaContext", Order = 1, GroupName = "10. BigFlow (GammaContext)",
                 Description = "Requiere GammaContext v1.5+ con licencia. En histórico/backtest requiere Tick Replay. Sin GammaContext se ignora.")]
        public bool UseBigFlow { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Bloquear si hay nivel BigFlow antes del TP1", Order = 2, GroupName = "10. BigFlow (GammaContext)",
                 Description = "LONG: resistencia BigFlow por encima más cerca que el TP1. SHORT: soporte por debajo. Apagado = solo registra.")]
        public bool UseBigFlowRoomFilter { get; set; }

        [NinjaScriptProperty, Range(0.1, 5.0)]
        [Display(Name = "Espacio mínimo (× distancia a TP1)", Order = 3, GroupName = "10. BigFlow (GammaContext)",
                 Description = "1.0 = el nivel debe estar más allá del TP1. 0.5 = basta con la mitad del camino.")]
        public double BigFlowRoomFactor { get; set; }

        [Display(Name = "Modo ConsistentBidAsk (apagado = BigTrades)", Order = 4, GroupName = "10. BigFlow (GammaContext)")]
        public bool BigFlowConsistentBidAsk { get; set; }

        [NinjaScriptProperty, Range(1, 100000)]
        [Display(Name = "Volumen mínimo de burbuja", Order = 5, GroupName = "10. BigFlow (GammaContext)")]
        public int BigFlowMinVolume { get; set; }

        [Range(1, 60000)]
        [Display(Name = "Ventana de agregación (ms)", Order = 6, GroupName = "10. BigFlow (GammaContext)")]
        public int BigFlowAggWindowMs { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Barras para extremo", Order = 7, GroupName = "10. BigFlow (GammaContext)")]
        public int BigFlowExtremeBars { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Tolerancia de extremo (ticks)", Order = 8, GroupName = "10. BigFlow (GammaContext)")]
        public int BigFlowExtremeTolTicks { get; set; }

        [Display(Name = "Licencia (vacío = la del GEX Panel)", Order = 9, GroupName = "10. BigFlow (GammaContext)",
                 Description = "Si se deja vacío se usa la licencia guardada por el GEX Panel de GammaContext en este equipo.")]
        public string BigFlowLicenseKey { get; set; }

        [Display(Name = "Registrar señales en CSV", Order = 10, GroupName = "10. BigFlow (GammaContext)",
                 Description = "Documents\\NinjaTrader 8\\STC_BigFlow\\ — señales con su contexto BigFlow y trades del run, para validar.")]
        public bool BigFlowLogCsv { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Exigir confirmación (nivel a favor en la nube)", Order = 11, GroupName = "10. BigFlow (GammaContext)",
                 Description = "LONG: soporte BigFlow bajo el precio dentro/cerca de la nube. SHORT: resistencia. Apagado = solo se marca (BF✓) y se registra.")]
        public bool BigFlowRequireFavor { get; set; }

        [NinjaScriptProperty, Range(0.0, 5.0)]
        [Display(Name = "Cercanía del nivel a la nube (× ATR)", Order = 12, GroupName = "10. BigFlow (GammaContext)",
                 Description = "0 = el nivel debe estar dentro de la nube. 0.5 = hasta media ATR(50) por fuera del borde.")]
        public double BigFlowFavorATR { get; set; }

        // 11. Validación IA — sin [NinjaScriptProperty]: no entra en optimización ni plantillas
        [Display(Name = "Consultar IA en cada entrada (solo registro)", Order = 1, GroupName = "11. Validación IA",
                 Description = "En tiempo real, cada entrada se envía a Claude (Haiku 5.5) con el mismo prompt del indicador. " +
                               "La IA NO bloquea ni retrasa la entrada: su opinión se anota en Documentos\\NinjaTrader 8\\STC_IA_Follower_yyyyMMdd_v2.csv " +
                               "para medir después si sus rechazos habrían evitado pérdidas. En backtest/histórico no se consulta.")]
        public bool UseAIValidation { get; set; }

        [PasswordPropertyText(true)]
        [Display(Name = "API Key de Anthropic (Claude)", Order = 2, GroupName = "11. Validación IA",
                 Description = "Clave de la API de Anthropic (console.anthropic.com).")]
        public string AIApiKey { get; set; }

        [Range(0.0, 1.0)]
        [Display(Name = "Confianza mínima IA (0–1)", Order = 3, GroupName = "11. Validación IA",
                 Description = "Umbral con el que la IA marcaría la entrada como aprobada (se registra; no bloquea).")]
        public double AIMinConfidence { get; set; }

        // 12. Niveles GammaContext (Techo / Piso)
        [Display(Name = "Leer Techo y Piso de GammaContext", Order = 1, GroupName = "12. Niveles GammaContext",
                 Description = "Techo = Call Wall, Piso = Put Wall. Lee el GEX Panel abierto (o un GCIGexLevels en el gráfico). Solo en tiempo real. Registra cada señal en STC_Gamma_Follower_yyyyMMdd.csv.")]
        public bool UseGexLevels { get; set; }

        [Display(Name = "Vencimiento", Description = "IgualQueElPanel = el que esté seleccionado en el GEX Panel (los números coinciden con los que ves). Todos = estructura completa. Si el elegido lleva más de 10 min sin actualizarse se usa uno al día y se avisa.",
                 Order = 2, GroupName = "12. Niveles GammaContext")]
        public STCGexVencimiento GexExpiracion { get; set; }

        [Display(Name = "Dibujar niveles y distancias en el gráfico", Order = 3, GroupName = "12. Niveles GammaContext")]
        public bool GexDrawOnChart { get; set; }

        [Display(Name = "Bloquear si la pared está cerca (filtro)", Order = 4, GroupName = "12. Niveles GammaContext",
                 Description = "LARGO: no entra si el Techo (Call Wall) está a menos de N × stop por encima. CORTO: igual con el Piso (Put Wall). Sin GammaContext no hace nada. Solo en tiempo real.")]
        public bool UseGexRoomFilter { get; set; }

        [Range(0.0, 10.0)]
        [Display(Name = "Espacio mínimo hasta la pared (× stop)", Order = 5, GroupName = "12. Niveles GammaContext")]
        public double GexMinRoomR { get; set; }

        // Posición de las etiquetas movidas a mano (se guarda con el workspace)
        [Browsable(false)]
        public string GexLabelOffsets { get; set; }

        [Display(Name = "Exigir confirmación gamma (bloquear Γ✗)", Order = 6, GroupName = "12. Niveles GammaContext",
                 Description = "Las 4 preguntas del curso: régimen, distancia al Flip, espacio y sesgo (net DEX). Apagado = solo marca Γ✓/Γ✗, registra y se lo pasa a la IA. Sin validar.")]
        public bool UseGexConfirm { get; set; }

        [Range(0, 500)]
        [Display(Name = "Zona sin operar alrededor del Flip (pts)", Order = 7, GroupName = "12. Niveles GammaContext")]
        public double GexFlipPts { get; set; }

        [Range(0, 500)]
        [Display(Name = "Espacio mínimo hasta el siguiente nivel (pts)", Order = 8, GroupName = "12. Niveles GammaContext")]
        public double GexEspacioPts { get; set; }

        // 7. Visualización
        [NinjaScriptProperty]
        [Display(Name = "Mostrar nube en chart", Order = 1, GroupName = "7. Visualización")]
        public bool ShowCloudInStrategy { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Mostrar tablero de condiciones", Order = 2, GroupName = "7. Visualización")]
        public bool ShowDashboard { get; set; }

        [Display(Name = "Posición del tablero", Order = 3, GroupName = "7. Visualización")]
        public TextPosition DashboardPosition { get; set; }

        [Display(Name = "Marcar señales bloqueadas por filtros (✗)", Order = 4, GroupName = "7. Visualización",
                 Description = "Pone una ✗ gris con el motivo (ADX, contra el día, extendido, cooldown, BigFlow, gamma…) donde hubo señal pero no se entró. No marca las de fuera de horario.")]
        public bool MarcarBloqueadas { get; set; }

        [Range(1, 500)]
        [Display(Name = "Marcas ✗ visibles hacia atrás", Order = 5, GroupName = "7. Visualización",
                 Description = "Cuántas ✗ de señales bloqueadas quedan en el gráfico, desde la más reciente hacia atrás (incluye días anteriores salvo 'Solo las del día'). Las entradas tomadas se ven siempre.")]
        public int MaxMarcasVisibles { get; set; }

        [Display(Name = "Marcas ✗ solo del día", Order = 6, GroupName = "7. Visualización",
                 Description = "Encendido: al empezar una sesión nueva se borran las ✗ del día anterior.")]
        public bool SoloMarcasDelDia { get; set; }

        // Posición del tablero tras moverlo con el mouse (se guarda con el workspace)
        [Browsable(false)]
        public double DashboardX { get; set; }
        [Browsable(false)]
        public double DashboardY { get; set; }
        [Browsable(false)]
        public bool DashboardMinimized { get; set; }
    }
}
