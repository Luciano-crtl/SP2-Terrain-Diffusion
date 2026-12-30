"""Names of settlements: made-up syllables, one "accent" for each area of about 400 km.

A square's place in a PERIOD x PERIOD pattern of squares (983 km) picks a different entry of the accent's list, so no two
squares of an accent closer than that share a name."""
from __future__ import annotations

from functools import lru_cache

import numpy as np

from ..noise import hash2

PERIOD = 128
PRIME = 16411  # names in a list: the first prime above PERIOD ** 2
AREA = 52  # squares: about 400 km

_ACCENTS = (
    ("Al Bar Bel Bran Cal Cor Dar Del Dor El Fal Far Gal Gor Hal Har Ial Jor Kal Kel Lan Lor Mal Mar Mel Mor Nal Nor Or Pal Per "
     "Ral Ren Ros Sal Sel Sol Tal Tar Tor Ul Val Var Vel Ver Vor Wen Zar",
     "a e i o an en in or ar el il ur",
     "da dell den dor dra fell ford gar go han ken la lin lo mar mere mond na nor ra ran ro sa stead ta ton tor va ven vik wick zo"),
    ("Ab Ac Am Ar Av Be Ca Ce Ci Co Cu Di Do Es Fe Ga Gi Gua Ib Il Ita Ja Je La Le Li Lu Ma Mi Mo Na Ni No Pa Pe Pi Po Qui Ra Ri "
     "Ro Sa Se Si Ta Te Ti Vi",
     "ra re ri ro la le li na ne ni ma mi",
     "bao bela bira caia cema dade dora gua jara lena lina lito mar nha nova pira pua queba rai ranga rema rina runa sal tiba tinga "
     "toba una vera vila ziro zul"),
    ("As Bjor Bo Bryn Dag Ei El Fal Fin Fjor Fro Gar Grim Gul Hag Haf Hel Hol Hrim Iv Jar Kol Kval Lang Lei Lind Mo Nes Nid Od Ran "
     "Rog Ros Sig Skar Skog Snor Sol Stav Stor Svar Sund Tor Tron Ulv Vest Vin Yl",
     "a e i o u an en er ar al or und",
     "berg bo borg bu by dal eid fell fjell fors gard ham heim holt hus land lund mark mo nes rud sand set sjo stad sund tun vag vang vik "
     "voll as"),
    ("Ai Aka Ama Asa Chi Dai E Fu Ha Hari Hi Hoshi I Ina Ka Kami Kawa Ki Ko Ku Ma Maki Mi Mina Mori Mu Na Naga Ni Nishi No O Oka Sa "
     "Saku Shi So Su Ta Taka Te To Tsu U Wa Ya Yo Yu",
     "ma na ka ra ri shi no mi ki sa to ga",
     "bana bara buro chi da dake gawa hama hara hashi hira jima kawa kura machi mori mura naka no oka saki sato sawa shima shiro ta taki "
     "tani tsu wara yama zaki"),
)


@lru_cache(maxsize=len(_ACCENTS))
def _list(accent: int) -> tuple:
    a, b, c = (part.split() for part in _ACCENTS[accent])
    every = {x + z for x in a for z in c} | {x + y + z for x in a for y in b for z in c}
    if len(every) < PRIME:
        raise ValueError(f"accent {accent}: only {len(every)} names")
    names = sorted(every)
    key = hash2(accent, 991, np.arange(len(names)), np.zeros(len(names), dtype=np.int64))
    return tuple(names[i] for i in np.argsort(key, kind="stable")[:PRIME])


def name(seed: int, si: int, sj: int, kind: str = "") -> str:
    """The name of the settlement of square (si, sj). kind: what the place is ("port", "mouth", "crossing", "mine"), or "":
    some names say it."""
    bend = hash2(seed, 910, si // 8, sj // 8)
    ai, aj = (si + int(bend % 9) - 4) // AREA, (sj + int(bend // 16 % 9) - 4) // AREA
    accent = int(hash2(seed, 911, ai, aj)) % len(_ACCENTS)
    place = (si % PERIOD) * PERIOD + sj % PERIOD
    k = (place * (1 + int(hash2(seed, 912, accent, 0)) % (PRIME - 1)) + int(hash2(seed, 913, accent, 0))) % PRIME
    base = _list(accent)[k]
    if int(hash2(seed, 914, si, sj)) % 100 < 30:
        form = {"port": "Port {}", "mouth": "{} Mouth", "crossing": "{} Bridge", "mine": "Mount {}", "stop": "{} Junction"}.get(kind)
        if form:
            return form.format(base)
    return base
