"""
Evalúa contra el precio real cada señal que la IA o los filtros dejaron registrada.

Pregunta que responde: ¿las señales que la IA aprobó o rechazó, o que un filtro
bloqueó, habrían ganado o perdido? Así se mide si la IA y los filtros aportan.

Fuentes (en Documentos\\NinjaTrader 8):
  STC_IA_yyyyMMdd_v*.csv           decisiones de la IA del indicador (SmoothTrendCloud)
  STC_IA_Follower_yyyyMMdd_v*.csv  opiniones de la IA en las entradas de STCFollower
  STC_rechazadas_yyyyMMdd.csv      señales bloqueadas por filtros del indicador
  db\\tick\\<instrumento>\\*.Last.ncd  ticks guardados por NT8 (se decodifican con NcdTicks)

Regla de resultado (igual para todas):
  entrada = cierre registrado de la vela de señal (o el último tick a esa hora);
  stop    = el registrado (stop_ticks) o, si no hay, --stop-pts;
  gana +R si el precio llega primero a R veces el stop a favor, pierde -1R si toca el stop;
  si a las 15:59 no tocó ninguno, cuenta lo que lleve en R.
  Es la operación de 1 contrato al objetivo; no incluye breakeven ni comisiones.

Uso:
  python evaluar_senales.py                    (todos los días con registros y ticks)
  python evaluar_senales.py --desde 20261228 --hasta 20270108
  python evaluar_senales.py --stop-pts 37.5 --detalle
"""
import argparse, bisect, csv, datetime as dt, glob, os, statistics, subprocess, sys
from collections import defaultdict

NT8 = os.path.join(os.path.expanduser('~'), 'OneDrive', 'Documentos', 'NinjaTrader 8')
if not os.path.isdir(NT8):
    NT8 = os.path.join(os.path.expanduser('~'), 'Documents', 'NinjaTrader 8')
AQUI = os.path.dirname(os.path.abspath(__file__))
TICK = {'NQ': 0.25, 'MNQ': 0.25, 'ES': 0.25, 'MES': 0.25, 'YM': 1.0, 'MYM': 1.0}


def leer_csv(path):
    with open(path, encoding='utf-8', errors='replace') as f:
        return list(csv.reader(f))


def fecha_archivo(path):
    for parte in os.path.basename(path).replace('.', '_').split('_'):
        if len(parte) == 8 and parte.isdigit():
            return parte
    return ''


def cargar_senales(desde, hasta):
    """Devuelve una lista de dicts: fuente, t, inst, dir, setup, close, stop_pts, decision, conf, motivo."""
    out = []
    dentro = lambda p: desde <= fecha_archivo(p) <= hasta
    for path in sorted(glob.glob(os.path.join(NT8, 'STC_IA_*.csv'))):
        if not dentro(path):
            continue
        fuente = 'IA estrategia' if 'Follower' in path else 'IA indicador'
        for r in leer_csv(path)[1:]:
            if len(r) < 19:
                continue
            inst = r[1]
            tk = TICK.get(inst.split()[0], 0.25)
            try:
                out.append(dict(fuente=fuente, t=dt.datetime.strptime(r[0], '%Y-%m-%d %H:%M:%S'), inst=inst,
                                setup=r[2], dir=r[3], decision='aprobada' if r[4] == '1' else 'rechazada',
                                conf=float(r[5]), close=float(r[6]), stop_pts=float(r[7]) * tk, motivo=r[-1]))
            except ValueError:
                pass
    for path in sorted(glob.glob(os.path.join(NT8, 'STC_rechazadas_*.csv'))):
        if not dentro(path):
            continue
        for r in leer_csv(path)[1:]:
            if len(r) < 5 or r[4] in ('Horario', 'IA'):     # IA ya viene de su propio registro
                continue
            try:
                out.append(dict(fuente='Filtros indicador', t=dt.datetime.strptime(r[0], '%Y-%m-%d %H:%M:%S'),
                                inst=r[1], setup=r[3], dir=r[2], decision=r[4], conf=None, close=None,
                                stop_pts=None, motivo=r[-1]))
            except ValueError:
                pass
    # Una sola fila por fuente, minuto, instrumento, setup y dirección: del 11 al 17 de dic de 2026
    # el indicador registraba la misma señal en cada tick (cientos por día).
    unicas, vistas = [], set()
    for s in out:
        k = (s['fuente'], s['t'].strftime('%Y%m%d%H%M'), s['inst'], s['setup'], s['dir'])
        if k not in vistas:
            vistas.add(k)
            unicas.append(s)
    return unicas


def cargar_ticks(inst, desde, hasta, cache):
    """Decodifica db/tick/<inst> con NcdTicks (se compila la primera vez) y devuelve (tiempos, precios)."""
    carpeta = os.path.join(NT8, 'db', 'tick', inst)
    if not os.path.isdir(carpeta):
        return None
    os.makedirs(cache, exist_ok=True)
    salida = os.path.join(cache, f"{inst.replace(' ', '_')}_{desde}_{hasta}.csv")
    proj = os.path.join(AQUI, 'NcdTicks')
    r = subprocess.run(['dotnet', 'run', '-c', 'Release', '--project', proj, '--', carpeta, desde, hasta, salida],
                       capture_output=True, text=True)
    if r.returncode != 0 or not os.path.exists(salida):
        print(f'  [aviso] no se pudieron leer los ticks de {inst}: {r.stderr.strip()[:200]}')
        return None
    T, P = [], []
    with open(salida) as f:
        for linea in f:
            a, b = linea.rstrip().split(',')
            T.append(dt.datetime.strptime(a, '%Y-%m-%d %H:%M:%S.%f'))
            P.append(float(b))
    return T, P


def resultado(T, P, s, R, stop_def):
    """R ganadas/perdidas de la señal s con objetivo R; None si no hay ticks después de la señal."""
    i = bisect.bisect_right(T, s['t']) - 1
    if i < 0 or i >= len(T) - 1 or T[-1] <= s['t']:
        return None
    entrada = s['close'] if s['close'] is not None else P[i]
    stop = s['stop_pts'] or stop_def
    d = 1 if s['dir'] == 'LONG' else -1
    fin = s['t'].replace(hour=15, minute=59, second=0)
    if s['t'] >= fin:
        fin = fin + dt.timedelta(days=1)
    ultimo = entrada
    for j in range(i + 1, len(T)):
        if T[j] > fin:
            break
        ultimo = P[j]
        m = (P[j] - entrada) * d
        if m >= stop * R:
            return float(R)
        if m <= -stop:
            return -1.0
    if T[-1] < fin:
        return None          # la sesión todavía no termina en los ticks guardados
    return round((ultimo - entrada) * d / stop, 2)


def resumen(nombre, vals):
    vals = [v for v in vals if v is not None]
    if not vals:
        return f'  {nombre:34} sin datos'
    n = len(vals)
    media = sum(vals) / n
    ee = statistics.stdev(vals) / n ** 0.5 if n > 1 else float('nan')
    gan = sum(v > 0 for v in vals)
    return f'  {nombre:34} n={n:3}  total {sum(vals):+6.1f}R  media {media:+.2f}R ±{ee:.2f}  ganadoras {gan}/{n}'


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--desde', default='20261218',
                    help='primer día (yyyyMMdd); antes del 18-dic-2026 los registros de filtros están inflados')
    ap.add_argument('--hasta', default=dt.date.today().strftime('%Y%m%d'))
    ap.add_argument('--stop-pts', type=float, default=37.5,
                    help='stop para señales sin stop registrado (bloqueadas por filtros); 37.5 = stop típico de Range100')
    ap.add_argument('--detalle', action='store_true', help='lista cada señal con su resultado')
    a = ap.parse_args()

    senales = cargar_senales(a.desde, a.hasta)
    if not senales:
        print('No hay señales registradas en ese periodo.')
        return
    cache = os.path.join(AQUI, 'obj', 'ticks')
    desde = min(s['t'] for s in senales).strftime('%Y%m%d')
    hasta = max(s['t'] for s in senales).strftime('%Y%m%d')
    ticks = {}
    for inst in sorted({s['inst'] for s in senales}):
        ticks[inst] = cargar_ticks(inst, desde, hasta, cache)

    grupos = defaultdict(lambda: {1: [], 2: []})
    sin = 0
    filas = []
    for s in sorted(senales, key=lambda x: x['t']):
        tp = ticks.get(s['inst'])
        if not tp:
            sin += 1
            continue
        r1 = resultado(*tp, s, 1, a.stop_pts)
        r2 = resultado(*tp, s, 2, a.stop_pts)
        if r1 is None:
            sin += 1
            continue
        claves = [f"{s['fuente']} · {s['decision']}"]
        if s['conf'] is not None:
            c = s['conf']
            tramo = '<40%' if c < 0.40 else '40-49%' if c < 0.50 else '50-59%' if c < 0.60 else '≥60%'
            claves.append(f"{s['fuente']} · confianza {tramo}")
        for k in claves:
            grupos[k][1].append(r1)
            grupos[k][2].append(r2)
        filas.append((s, r1, r2))

    print(f'\nEvaluación de señales {desde}–{hasta}  (objetivo 1R y 2R, cierre a las 15:59; '
          f'stop de filtros = {a.stop_pts} pts)')
    if sin:
        print(f'  {sin} señales sin ticks después (día en curso o NT8 aún no guardó los ticks): no se cuentan')
    for R in (1, 2):
        print(f'\n── Objetivo {R}R ──')
        for k in sorted(grupos):
            print(resumen(k, grupos[k][R]))
    print('\nCómo leerlo:')
    print('  · IA: aporta si las APROBADAS (o las de más confianza) rinden mejor que las RECHAZADAS.')
    print('    Si todo sale rechazado, la IA equivale a "no operar" y no se puede juzgar todavía.')
    print('  · Filtros: un filtro aporta si lo que BLOQUEA rinde peor que lo que deja pasar')
    print('    (lo que pasó los filtros = las señales que llegaron a la IA del indicador).')
    print('  · ±: error estándar. Una diferencia menor que ~2 errores estándar puede ser azar.')
    if a.detalle:
        print('\nDetalle:')
        for s, r1, r2 in filas:
            conf = f"{s['conf'] * 100:.0f}%" if s['conf'] is not None else '   '
            print(f"  {s['t']:%Y-%m-%d %H:%M} {s['inst'].split()[0]:4} {s['setup'][:5]:5} {s['dir']:5} "
                  f"{s['fuente']:17} {s['decision']:10} {conf:>4}  1R:{r1:+5.2f}  2R:{r2:+5.2f}  {s['motivo'][:60]}")


if __name__ == '__main__':
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
    main()
