// Cliente de IA compartido por el indicador SmoothTrendCloud y la estrategia STCFollower:
// mismo prompt, mismo modelo, mismo formato de registro.
#region Using declarations
using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using NinjaTrader.NinjaScript;
using Newtonsoft.Json.Linq;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    public static class STCIA
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        private static readonly object _logLock = new object();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Datos de la barra de señal que viajan al hilo de la consulta IA
        public sealed class Datos
        {
            public string   Direction, Setup, Instrument, BigFlow;
            public string   Gamma, GammaMarca;   // contexto GammaContext (JSON) y su marca Γ✓/Γ✗; null = sin datos
            public double   Open, Close, High, Low, Trigger, Smooth, CloudTicks;
            public int      BarsInColor;
            public double   Rsi, AtrTicks, VolRatio, ExtAtr, Adx, VwapTicks, StopTicks, Tp1R;
            public double   PrevHigh, PrevLow, PrevClose, SesHigh, SesLow, Speed, MinConf;
            public string   Velas;
            public double   TickSz;
            public TimeSpan Hora;
        }

        // Últimas n velas cerradas ANTES de la señal, de la más vieja a la más nueva,
        // como [apertura, máximo, mínimo, cierre] en ticks relativos al cierre de la señal.
        public static string VelasRecientes(ISeries<double> Open, ISeries<double> High, ISeries<double> Low,
                                            ISeries<double> Close, int CurrentBar, double TickSize, int n)
        {
            if (TickSize <= 0) return "[]";
            int k = Math.Min(n, CurrentBar);
            var sb = new StringBuilder("[");
            for (int i = k; i >= 1; i--)
            {
                double c0 = Close[0];
                sb.Append('[')
                  .Append(((Open[i]  - c0) / TickSize).ToString("F0", Inv)).Append(',')
                  .Append(((High[i]  - c0) / TickSize).ToString("F0", Inv)).Append(',')
                  .Append(((Low[i]   - c0) / TickSize).ToString("F0", Inv)).Append(',')
                  .Append(((Close[i] - c0) / TickSize).ToString("F0", Inv)).Append(']');
                if (i > 1) sb.Append(',');
            }
            return sb.Append(']').ToString();
        }

        // Etiqueta de sesión neutra: el modelo recibe la hora, no un juicio
        public static string SesionNY(TimeSpan t)
        {
            double h = t.TotalHours;
            return h >= 9.5  && h < 11.5  ? "apertura-NY"
                 : h >= 11.5 && h < 14.0  ? "mediodia-NY"
                 : h >= 14.0 && h <= 16.0 ? "tarde-NY"
                 : "fuera-RTH";
        }

        public const string SYSTEM_IA =
            "Eres un analista técnico experto en futuros US (NQ, ES, MNQ). " +
            "Validas señales del indicador SmoothTrendCloud (nube entre dos EMA). Hay dos setups, " +
            "y el CÓDIGO ya verificó su condición base, horario y extensión respecto a la nube: " +
            "TrendStart = la línea rápida acaba de cruzar la lenta (inicio de tendencia; bars_in_color bajo es normal; " +
            "lo clave es que el cruce tenga fuerza: vela a favor con cuerpo, adx subiendo, volumen, y que no llegue " +
            "ya muy extendido). " +
            "CloudPullback = en tendencia establecida el precio tocó la nube y cerró a favor (lo clave es la calidad " +
            "del rechazo: mecha_rechazo_pct alta y vela a favor = rechazo fuerte). " +
            "mecha_rechazo_pct solo es relevante en CloudPullback; en TrendStart ignórala y mira cuerpo_pct y vela_a_favor. " +
            "En ambos: extension_atr > 0.75 = entrada tardía; stop_ticks es el riesgo. " +
            "niveles_r = distancia con signo, en múltiplos del riesgo, desde la entrada hasta el máximo/mínimo/cierre del " +
            "día anterior y el máximo/mínimo de la sesión actual (positivo = por encima; null = sin dato): un nivel " +
            "relevante a menos de tp1_r en la dirección de la operación es un obstáculo; romperlo a favor es una ventaja. " +
            "ultimas_velas = las 8 velas previas, de la más vieja a la más nueva, como [apertura, máximo, mínimo, cierre] " +
            "en ticks respecto al cierre de la señal: úsalas para ver si viene un impulso limpio o un rango/serrucho. " +
            "velocidad_barras = rapidez con que se forman las barras ahora frente a lo normal (1 = normal, >2 = muy " +
            "rápido/volátil, <0.5 = mercado lento). " +
            "bigflow es solo contexto (no se filtró): nivel de operaciones grandes en contra con su espacio en R y si hay " +
            "uno a favor (BF✓); en los datos el precio suele atravesar esos niveles, así que no rechaces solo por él. " +
            "gamma = contexto de opciones de GammaContext en tiempo real (null = sin datos; entonces ignóralo). " +
            "regimen long gamma = día de rango, los extremos tienden a devolverse: mejor largos cerca del Piso y cortos " +
            "cerca del Techo, la mitad del rango solo con sesgo claro; short gamma = día de tendencia, favorece seguir " +
            "rupturas como estas señales; zona gris = convicción baja. dist_flip_pts < 50 = zona ambigua junto al Flip, " +
            "donde el método recomienda no abrir posiciones. espacio_pts < 50 = poco recorrido hasta el siguiente nivel " +
            "(Techo, Piso o Freno) en la dirección de la operación; acelerador_delante_pts = nivel que puede acelerar el " +
            "movimiento a favor. net_dex > +500 favorece largos y < -500 cortos; |net_dex| > 3000 en contra es una " +
            "alerta fuerte. reglas resume cada pregunta (ok / no / neutro). Este contexto aún no está validado con los " +
            "resultados de este sistema: úsalo como confirmación o advertencia que sube o baja confidence, no como " +
            "única razón para rechazar. " +
            "Las barras son de rango fijo: el rango de la vela no informa volatilidad. " +
            "Rechaza solo si hay razón técnica clara en los datos. No repitas lo que el código ya filtró. " +
            "confidence = probabilidad de que la operación llegue al TP1 antes que al stop, de 0.0 a 1.0. " +
            "Referencia: el sistema sin filtrar acierta cerca del 50 % a 1R, así que 0.5 = señal promedio. " +
            "La señal solo se toma si approved es true Y confidence >= umbral_confianza; sé coherente: si apruebas, " +
            "que confidence alcance el umbral, y si no lo alcanza, approved = false. " +
            "reason = máximo 6 palabras. " +
            "Responde ÚNICAMENTE con JSON exacto: " +
            "{\"approved\":true/false,\"confidence\":0.0-1.0,\"reason\":\"máx 6 palabras\"}";

        // Esquema de salida estructurada (Claude): garantiza JSON válido con estos campos
        private const string SCHEMA_IA =
            "{\"type\":\"object\",\"properties\":{" +
            "\"approved\":{\"type\":\"boolean\"}," +
            "\"confidence\":{\"type\":\"number\"}," +
            "\"reason\":{\"type\":\"string\"}}," +
            "\"required\":[\"approved\",\"confidence\",\"reason\"]," +
            "\"additionalProperties\":false}";

        /// <summary>JSON con los datos de la señal que se envía al modelo.</summary>
        public static string Payload(Datos d)
        {
            // Vela medida de verdad (con la apertura):
            // mecha de rechazo = la del lado contrario a la dirección (inferior en LONG, superior en SHORT)
            bool   isLong    = d.Direction == "LONG";
            double rango     = d.High - d.Low;
            double cuerpoPct = rango > 0 ? Math.Abs(d.Close - d.Open) / rango : 0;
            double mechaPct  = rango > 0
                ? (isLong ? Math.Min(d.Open, d.Close) - d.Low : d.High - Math.Max(d.Open, d.Close)) / rango : 0;
            bool   velaAFavor = isLong ? d.Close >= d.Open : d.Close <= d.Open;
            var    ci = CultureInfo.InvariantCulture;

            string payload = "{" +
                $"\"setup\":\"{d.Setup}\"," +
                $"\"instrument\":\"{JEsc(d.Instrument)}\"," +
                $"\"direction\":\"{d.Direction}\"," +
                $"\"sesion\":\"{SesionNY(d.Hora)}\"," +
                $"\"hora\":\"{d.Hora:hh\\:mm}\"," +
                $"\"mecha_rechazo_pct\":{(mechaPct * 100).ToString("F0", ci)}," +
                $"\"cuerpo_pct\":{(cuerpoPct * 100).ToString("F0", ci)}," +
                $"\"vela_a_favor\":{(velaAFavor ? "true" : "false")}," +
                $"\"extension_atr\":{d.ExtAtr.ToString("F2", ci)}," +
                $"\"adx_14\":{d.Adx.ToString("F1", ci)}," +
                $"\"dist_vwap_ticks\":{d.VwapTicks.ToString("F0", ci)}," +
                $"\"cloud_width_ticks\":{d.CloudTicks.ToString("F1", ci)}," +
                $"\"bars_in_color\":{d.BarsInColor}," +
                $"\"rsi_14\":{d.Rsi.ToString("F1", ci)}," +
                $"\"atr_ticks\":{d.AtrTicks.ToString("F1", ci)}," +
                $"\"volume_ratio\":{d.VolRatio.ToString("F2", ci)}," +
                $"\"stop_ticks\":{d.StopTicks.ToString("F0", ci)}," +
                $"\"tp1_r\":{d.Tp1R.ToString("F2", ci)}," +
                $"\"bigflow\":\"{JEsc(string.IsNullOrEmpty(d.BigFlow) ? "sin datos" : d.BigFlow)}\"," +
                $"\"gamma\":{(string.IsNullOrEmpty(d.Gamma) ? "null" : d.Gamma)}," +
                "\"niveles_r\":{" +
                $"\"max_ayer\":{NivelR(d.PrevHigh, d)},\"min_ayer\":{NivelR(d.PrevLow, d)}," +
                $"\"cierre_ayer\":{NivelR(d.PrevClose, d)}," +
                $"\"max_sesion\":{NivelR(d.SesHigh, d)},\"min_sesion\":{NivelR(d.SesLow, d)}}}," +
                $"\"ultimas_velas\":{d.Velas ?? "[]"}," +
                $"\"velocidad_barras\":{(double.IsNaN(d.Speed) || double.IsInfinity(d.Speed) ? "null" : d.Speed.ToString("F2", ci))}," +
                $"\"umbral_confianza\":{d.MinConf.ToString("F2", ci)}" +
                "}";
            return payload;
        }

        public static async Task<(bool Approved, double Confidence, string Reason)>
            ValidarAsync(Datos d, double minConfidence, string provider, string apiKey)
        {
            string payload = Payload(d);

            string responseText;

            if (provider == "Claude")
            {
                // Claude Haiku 5.5 con salida estructurada (JSON garantizado por esquema).
                // effort "low": clasificación corta y sensible a latencia (timeout 10 s);
                // max_tokens deja margen por si el modelo decide razonar brevemente.
                string body = "{\"model\":\"claude-haiku-5-5\",\"max_tokens\":1024," +
                              "\"output_config\":{\"effort\":\"low\"," +
                              "\"format\":{\"type\":\"json_schema\",\"schema\":" + SCHEMA_IA + "}}," +
                              $"\"system\":\"{JEsc(SYSTEM_IA)}\"," +
                              $"\"messages\":[{{\"role\":\"user\",\"content\":\"{JEsc(payload)}\"}}]}}";

                var req = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.anthropic.com/v1/messages");
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("anthropic-version", "2023-06-01");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                var resp = await _http.SendAsync(req).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string msg = json;
                    try { msg = JObject.Parse(json)["error"]?["message"]?.ToString() ?? json; } catch { }
                    if (msg.Length > 200) msg = msg.Substring(0, 200);
                    throw new Exception($"HTTP {(int)resp.StatusCode}: {msg}");
                }
                var root = JObject.Parse(json);

                string stop = root["stop_reason"]?.ToString() ?? "";
                if (stop == "refusal")
                    return (false, 0, "IA se negó a evaluar");
                if (stop == "max_tokens")
                    throw new Exception("respuesta cortada (max_tokens)");

                // La respuesta puede traer bloques "thinking" antes del texto: leer por tipo
                responseText = "";
                var blocks = root["content"] as JArray;
                if (blocks != null)
                    foreach (var b in blocks)
                        if (b["type"]?.ToString() == "text")
                            responseText = b["text"]?.ToString() ?? "";
            }
            else // OpenAI
            {
                string body = $"{{\"model\":\"gpt-4o-mini\",\"max_tokens\":80," +
                              $"\"messages\":[" +
                              $"{{\"role\":\"system\",\"content\":\"{JEsc(SYSTEM_IA)}\"}}," +
                              $"{{\"role\":\"user\",\"content\":\"{JEsc(payload)}\"}}]}}";

                var req = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.openai.com/v1/chat/completions");
                req.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", apiKey);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                var resp = await _http.SendAsync(req).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                responseText = JObject.Parse(json)["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
            }

            // Extraer JSON de la respuesta
            int s = responseText.IndexOf('{');
            int e = responseText.LastIndexOf('}');
            if (s >= 0 && e > s)
                responseText = responseText.Substring(s, e - s + 1);

            var parsed  = JObject.Parse(responseText);
            bool ok     = parsed["approved"]?.Value<bool>() ?? false;
            double c    = parsed["confidence"]?.Value<double>() ?? 0;
            if (c > 1.0 && c <= 100.0) c /= 100.0;          // por si responde en porcentaje
            c = Math.Max(0.0, Math.Min(1.0, c));
            string rsn  = parsed["reason"]?.Value<string>() ?? "";
            return (ok && c >= minConfidence, c, rsn);
        }

        // Distancia con signo (en R) desde la entrada hasta un nivel; "null" si no hay dato
        private static string NivelR(double nivel, Datos d)
        {
            double riesgo = d.StopTicks * d.TickSz;
            if (double.IsNaN(nivel) || riesgo <= 0) return "null";
            return ((nivel - d.Close) / riesgo).ToString("F2", CultureInfo.InvariantCulture);
        }

        // ─── Registro de TODAS las decisiones de la IA (para medir si acierta) ─
        // Archivo _v3: agrega la columna gamma (Γ✓/Γ✗ + resumen). _v2 = setup, stop y BigFlow.
        /// <param name="archivo">nombre base, p. ej. "STC_IA_{fecha}_v2.csv"; se guarda en Documentos\NinjaTrader 8</param>
        public static void LogDecision(string archivo, string ts, Datos d, bool approved,
            double conf, string reason, string sesion)
        {
            try
            {
                var    ci   = CultureInfo.InvariantCulture;
                string path = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "NinjaTrader 8", archivo);
                string line = string.Join(",", ts, d.Instrument, d.Setup, d.Direction, approved ? "1" : "0",
                    conf.ToString("F2", ci), d.Close.ToString("F2", ci), d.StopTicks.ToString("F0", ci),
                    d.BarsInColor.ToString(ci), d.CloudTicks.ToString("F1", ci), d.Rsi.ToString("F1", ci),
                    d.AtrTicks.ToString("F1", ci), d.VolRatio.ToString("F2", ci), d.ExtAtr.ToString("F2", ci),
                    d.Adx.ToString("F1", ci), d.VwapTicks.ToString("F0", ci), sesion,
                    "\"" + (d.BigFlow ?? "").Replace("\"", "'") + "\"",
                    "\"" + (d.GammaMarca ?? "").Replace("\"", "'") + "\"",
                    "\"" + (reason ?? "").Replace("\"", "'").Replace("\r", "").Replace("\n", " ") + "\"") + "\n";
                lock (_logLock)
                {
                    if (!System.IO.File.Exists(path))
                        System.IO.File.WriteAllText(path,
                            "time,instrument,setup,direction,approved,confidence,close,stop_ticks,bars_in_color," +
                            "cloud_ticks,rsi,atr_ticks,volume_ratio,extension_atr,adx,vwap_dist_ticks,session," +
                            "bigflow,gamma,reason\n");
                    System.IO.File.AppendAllText(path, line);
                }
            }
            catch { }
        }

        // ─── Decisiones ya registradas (para redibujarlas al recargar) ──────────
        // En barras históricas no se consulta a la IA: sin esto, al recargar, una señal
        // que la IA rechazó en vivo aparecería como flecha normal.
        public sealed class Decision
        {
            public bool   Aprobada;
            public double Conf;
            public string Motivo;
        }

        public static string ClaveDecision(DateTime t, string instrumento, string setup, string direccion) =>
            t.ToString("yyyy-MM-dd HH:mm:ss", Inv) + "|" + instrumento + "|" + setup + "|" + direccion;

        /// <summary>Busca la decisión de esa señal: hora exacta y, si no, el mismo minuto.</summary>
        public static bool BuscarDecision(System.Collections.Generic.Dictionary<string, Decision> d, DateTime t,
                                          string instrumento, string setup, string direccion, out Decision dec)
        {
            dec = null;
            if (d == null || d.Count == 0) return false;
            return d.TryGetValue(ClaveDecision(t, instrumento, setup, direccion), out dec)
                || d.TryGetValue("m|" + t.ToString("yyyy-MM-dd HH:mm", Inv) + "|" + instrumento + "|" + setup + "|" + direccion, out dec);
        }

        /// <summary>Lee {prefijo}yyyyMMdd{sufijo} de los últimos <paramref name="dias"/> días.</summary>
        public static System.Collections.Generic.Dictionary<string, Decision> LeerDecisiones(
            string prefijo, string sufijo, int dias)
        {
            var r = new System.Collections.Generic.Dictionary<string, Decision>();
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "NinjaTrader 8");
                for (int i = dias; i >= 0; i--)
                {
                    string path = System.IO.Path.Combine(dir, prefijo + DateTime.Today.AddDays(-i).ToString("yyyyMMdd") + sufijo);
                    if (!System.IO.File.Exists(path)) continue;
                    string[] lineas;
                    lock (_logLock) lineas = System.IO.File.ReadAllLines(path);
                    for (int k = 1; k < lineas.Length; k++)
                    {
                        var c = CamposCsv(lineas[k]);
                        if (c.Count < 19) continue;   // _v2 sin columna gamma = 19 columnas; con gamma = 20
                        double conf;
                        double.TryParse(c[5], NumberStyles.Float, Inv, out conf);
                        var dec = new Decision { Aprobada = c[4] == "1", Conf = conf, Motivo = c[c.Count - 1] };
                        r[c[0] + "|" + c[1] + "|" + c[2] + "|" + c[3]] = dec;
                        // Respaldo por minuto: al recargar, la barra puede cerrar unos segundos distinta
                        if (c[0].Length >= 16)
                            r["m|" + c[0].Substring(0, 16) + "|" + c[1] + "|" + c[2] + "|" + c[3]] = dec;
                    }
                }
            }
            catch { }
            return r;
        }

        private static System.Collections.Generic.List<string> CamposCsv(string linea)
        {
            var campos = new System.Collections.Generic.List<string>();
            var sb = new StringBuilder();
            bool enComillas = false;
            foreach (char ch in linea)
            {
                if (ch == '"') enComillas = !enComillas;
                else if (ch == ',' && !enComillas) { campos.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
            campos.Add(sb.ToString());
            return campos;
        }

        /// <summary>Motivo recortado para que quepa junto a la vela.</summary>
        public static string Corto(string s, int max)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max - 1) + "…";
        }

        public static string JEsc(string s) =>
            s.Replace("\\", "\\\\").Replace("\"", "\\\"")
             .Replace("\n", "\\n").Replace("\r", "");
    }
}
