"""Stream official source records as JSON Lines. Cache completed downloads atomically."""
import argparse
import csv
from collections import defaultdict
import io
import json
import os
import re
import shutil
import sys
import tempfile
import time
import unicodedata
import urllib.request
import zipfile
from pathlib import Path


def download(url):
    path = args.cache / url.replace("https://", "").replace("/", "_")
    if path.exists() and not args.refresh:
        return path
    args.cache.mkdir(parents=True, exist_ok=True)
    for attempt in range(4):
        with tempfile.NamedTemporaryFile(dir=args.cache, delete=False) as f:
            try:
                with urllib.request.urlopen(url, timeout=90) as response:
                    shutil.copyfileobj(response, f)
                f.flush()
                os.replace(f.name, path)
                return path
            except OSError:
                Path(f.name).unlink(missing_ok=True)
                if attempt == 3:
                    raise
                time.sleep(2 ** attempt)


def emit(**row):
    print(json.dumps(row, ensure_ascii=False))


def zipped(url):
    with zipfile.ZipFile(download(url)) as archive:
        name = next(n for n in archive.namelist() if n.lower().endswith(".txt"))
        with archive.open(name) as member:
            yield from csv.DictReader(io.TextIOWrapper(member, encoding="utf-8-sig"), delimiter="|", quoting=csv.QUOTE_NONE)


def us():
    gaz = "https://www2.census.gov/geo/docs/maps-data/data/gazetteer/2025_Gazetteer/2025_Gaz_{}_national.zip"
    states = {r["USPS"]: r for r in zipped(gaz.format("state")) if r["USPS"] != "PR"}
    counties = {}
    for r in zipped(gaz.format("counties")):
        st = r["USPS"]
        if st not in states or args.state and args.state != st:
            continue
        counties[r["GEOID"]] = r["NAME"]
        emit(country="US", state=st, state_name=states[st]["NAME"], municipality=r["NAME"], mid=r["GEOID"])
    estimates = download("https://www2.census.gov/programs-surveys/popest/datasets/2020-2024/cities/totals/sub-est2024.csv")
    place_counties = defaultdict(set)
    postals = defaultdict(set)
    crosswalk = download("https://www2.census.gov/geo/docs/maps-data/data/rel2020/zcta520/tab20_zcta520_place20_natl.txt")
    with crosswalk.open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f, delimiter="|"):
            if row["GEOID_PLACE_20"] and row["GEOID_ZCTA5_20"] and int(row["AREALAND_PART"] or 0) > 0:
                postals[row["GEOID_PLACE_20"]].add(row["GEOID_ZCTA5_20"])
    with estimates.open(encoding="latin-1") as f:
        pop = {}
        for row in csv.DictReader(f):
            place = row["STATE"] + row["PLACE"]
            if row["SUMLEV"] == "162":
                pop[place] = int(row["POPESTIMATE2024"])
            if row["SUMLEV"] == "157":
                place_counties[place].add(row["STATE"] + row["COUNTY"])
    # The 2020 place-by-county reference also covers census-designated places, which population estimates omit.
    with download("https://www2.census.gov/geo/docs/reference/codes2020/national_place_by_county2020.txt").open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f, delimiter="|"):
            place_counties[row["STATEFP"] + row["PLACEFP"]].add(row["STATEFP"] + row["COUNTYFP"])
    # GNIS county codes cover places created after 2020 and Connecticut planning regions.
    gnis_county, populated = {}, []
    for r in zipped("https://prd-tnm.s3.amazonaws.com/StagedProducts/GeographicNames/DomesticNames/DomesticNames_National_Text.zip"):
        if r["feature_class"] in ("Census", "Civil", "Populated Place"):
            gnis_county[r["feature_id"]] = r["state_numeric"] + r["county_numeric"]
        if r["feature_class"] == "Populated Place" and not args.places_only:
            populated.append(r)
    gnis_ids = set()
    for r in zipped(gaz.format("place")):
        st = r["USPS"]
        if st not in states or args.state and args.state != st:
            continue
        name = re.sub(r" (?:city|town|village|CDP|borough|municipality)$", "", r["NAME"])
        gnis_ids.add(r["ANSICODE"].lstrip("0"))
        mids = sorted(m for m in place_counties[r["GEOID"]] if m in counties)
        if not mids and gnis_county.get(r["ANSICODE"].lstrip("0")) in counties:
            mids = [gnis_county[r["ANSICODE"].lstrip("0")]]
        mid = mids[0] if len(mids) == 1 else None
        emit(country="US", state=st, state_name=states[st]["NAME"], name=name, alias=r["NAME"], source="Census Gazetteer",
             mid=mid, municipality=counties.get(mid), mids=mids, postal_codes=sorted(postals[r["GEOID"]]),
             external=r["GEOID"], latitude=r["INTPTLAT"], longitude=r["INTPTLONG"], population=pop.get(r["GEOID"]), kind=r["LSAD"])
    if args.places_only:
        return
    by_fips = {r["GEOID"]: st for st, r in states.items()}
    for r in populated:
        st = by_fips.get(r["state_numeric"])
        if not st or args.state and args.state != st or r["feature_id"] in gnis_ids or r["feature_name"].endswith("(historical)"):
            continue
        mid = r["state_numeric"] + r["county_numeric"]
        emit(country="US", state=st, state_name=states[st]["NAME"], name=r["feature_name"], source="USGS GNIS",
             external=r["feature_id"], mid=mid if mid in counties else None, municipality=counties.get(mid),
             latitude=r["prim_lat_dec"] or None, longitude=r["prim_long_dec"] or None, kind="Populated Place")


def catalogue(path, optional=False):
    p = download("https://gaia.inegi.org.mx/wscatgeo/v2/" + path)
    data = json.loads(p.read_text(encoding="utf-8-sig"))
    if optional and str(data.get("result")) == "404":
        return []
    if "datos" not in data:
        raise ValueError(f"Incomplete INEGI response for {path}")
    return data["datos"]


def fold(value):
    text = unicodedata.normalize("NFD", value or "")
    return " ".join("".join(c for c in text if unicodedata.category(c) != "Mn").lower().split())


def sepomex(path):
    """Index an operator-downloaded SEPOMEX CPdescarga.txt by INEGI municipality key and folded place name."""
    codes = defaultdict(lambda: defaultdict(set))
    with open(path, encoding="latin-1", newline="") as f:
        next(f)  # Publisher notice precedes the header.
        for row in csv.DictReader(f, delimiter="|", quoting=csv.QUOTE_NONE):
            mid = row["c_estado"].zfill(2) + row["c_mnpio"].zfill(3)
            for name in {row["d_ciudad"], row["d_asenta"]} - {""}:
                codes[mid][fold(name)].add(row["d_codigo"].zfill(5))
    return codes


def mx():
    postal = sepomex(args.sepomex) if args.sepomex else {}
    for s in catalogue("mgee"):
        code = s["nom_abrev"].replace(".", "").upper()
        if args.state and args.state not in (s["cve_ent"], code):
            continue
        for m in catalogue("mgem/" + s["cve_ent"]):
            base = dict(country="MX", state=code, state_name=s["nomgeo"], municipality=m["nomgeo"], mid=m["cvegeo"])
            emit(**base)
            locs = {}
            for r in catalogue("localidades/" + m["cvegeo"]):
                if str(r.get("estatus", 1)) == "0":
                    continue
                locs[r["cve_loc"]] = r["nomgeo"]
                codes = postal.get(m["cvegeo"], {}).get(fold(r["nomgeo"]), ())
                emit(**base, name=r["nomgeo"], source="INEGI", external=r["cvegeo"], postal_codes=sorted(codes), latitude=r.get("latitud") or None,
                     longitude=r.get("longitud") or None, population=int(r["pob_total"]) if str(r.get("pob_total")).isdigit() else None,
                     kind="Cabecera" if r["cve_loc"] == m.get("cve_cab") else r["ambito"])
            if args.neighborhoods:
                for r in catalogue("asentamientos/" + s["cve_ent"] + "/" + m["cve_mun"], optional=True):
                    if r["cve_loc"] in locs:
                        emit(**base, name=r["nom_asen"] + ", " + locs[r["cve_loc"]], source="INEGI Asentamientos",
                             external=r["cvegeo"], kind=r["tipo_asen"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--country", required=True, help="US, MX or US,MX")
    parser.add_argument("--state")
    parser.add_argument("--cache", type=Path, default=Path("data/geography"))
    parser.add_argument("--places-only", action="store_true")
    parser.add_argument("--neighborhoods", action="store_true")
    parser.add_argument("--refresh", action="store_true")
    parser.add_argument("--sepomex", type=Path, help="CPdescarga.txt from Correos de México, matched by municipality and place name")
    args = parser.parse_args()
    countries = [c.strip().upper() for c in args.country.split(",") if c.strip()]
    if not countries or any(c not in ("US", "MX") for c in countries):
        parser.error("--country must be US, MX or US,MX")
    for country in dict.fromkeys(countries):
        (us if country == "US" else mx)()
