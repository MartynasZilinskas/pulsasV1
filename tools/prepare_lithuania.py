"""Build the Lithuanian map from the two Registrų centras downloads. See geography/README.md."""

import json
import sys
from pathlib import Path

import shapely as geo
from pyproj import Transformer
from shapely.geometry import mapping, shape


# County and settlement IDs are from the address register, not GeoJSON feature indexes.
counties = {
    "AA": (1, 10278, "Alytaus", "Alytus"),
    "KA": (2, 17507, "Kauno", "Kaunas"),
    "LA": (3, 18067, "Klaipėdos", "Klaipėda"),
    "MA": (4, 20249, "Marijampolės", "Marijampolė"),
    "PA": (5, 23485, "Panevėžio", "Panevėžys"),
    "SA": (6, 28338, "Šiaulių", "Šiauliai"),
    "TA": (7, 29032, "Tauragės", "Tauragė"),
    "EA": (8, 29090, "Telšių", "Telšiai"),
    "UA": (9, 29644, "Utenos", "Utena"),
    "VA": (10, 31003, "Vilniaus", "Vilnius"),
}
regions = {
    "KUN": ("Pietų Lietuva", ["KA", "MA", "AA"]),
    "VNO": ("Rytų Lietuva", ["VA", "UA"]),
    "PLQ": ("Vakarų Lietuva", ["LA", "TA", "EA"]),
    "SQQ": ("Šiaurės Lietuva", ["SA", "PA"]),
}
project = Transformer.from_crs(3346, 4326, always_xy=True)


def read(path, key, ids):
    data = json.loads(path.read_bytes())
    if data["crs"]["properties"]["name"] != "EPSG:3346":
        raise ValueError(f"Expected EPSG:3346 in {path}")
    selected = {}
    for feature in data["features"]:
        code = int(feature["properties"][key])
        if code in ids:
            if code in selected:
                raise ValueError(f"Duplicate {key} {code}")
            selected[code] = shape(feature["geometry"])
    if ids != selected.keys():
        raise ValueError(f"Missing {key}: {ids - selected.keys()}")
    return selected


def feature(code, name, level, parent, polygon):
    projected = geo.transform(polygon, project.transform, interleaved=False)
    # Vilnius includes a separate sub-centimetre polygon in the register.
    rounded = geo.transform(projected, lambda xy: xy.round(10 if level == "city" else 5))
    if not rounded.is_valid or rounded.is_empty:
        raise ValueError(f"{code}: {geo.is_valid_reason(rounded)}")
    return {
        "type": "Feature", "id": code,
        "properties": {"name": name, "level": level, "parent": parent},
        "geometry": mapping(geo.orient_polygons(rounded)),
    }


def build(source):
    raw = read(source / "counties.geojson", "APS_KODAS", {c[0] for c in counties.values()})
    cities = read(source / "settlements.geojson", "GYV_KODAS", {c[1] for c in counties.values()})
    ordered = [raw[c[0]] for c in counties.values()]
    if not geo.coverage_is_valid(ordered):
        raise ValueError("Invalid county coverage")
    shapes = dict(zip(counties, geo.coverage_simplify(ordered, 300), strict=True))
    yield feature("LT", "Lietuva", "country", None, geo.coverage_union_all(list(shapes.values())))
    for region, (name, members) in regions.items():
        merged = geo.coverage_union_all([shapes[key] for key in members])
        yield feature(region, name, "macroregion", "LT", merged)
        for key in members:
            _, city_id, county, city = counties[key]
            county_feature = feature(key, county + " apskritis", "county", region, shapes[key])
            yield county_feature
            town = feature(key[0] + "M", city, "city", key, cities[city_id].simplify(35))
            # The simplified Klaipėda coast can cross the independently simplified city.
            boundary = shape(county_feature["geometry"])
            outline = shape(town["geometry"])
            if not boundary.covers(outline):
                clipped = outline.intersection(boundary.buffer(-1e-9, join_style="mitre"))
                town["geometry"] = mapping(geo.orient_polygons(clipped))
            yield town


def validate(features):
    areas = {f["id"]: shape(f["geometry"]) for f in features}
    if len(areas) != 25 or len(features) != len(areas):
        raise ValueError("Expected 25 unique areas")
    for f in features:
        parent = f["properties"]["parent"]
        if not areas[f["id"]].is_valid or areas[f["id"]].is_empty:
            raise ValueError(f"Invalid geometry for {f['id']}")
        if parent and not areas[parent].covers(areas[f["id"]]):
            raise ValueError(f"{f['id']} outside {parent}")
    for code in ["LT", *regions]:
        children = [areas[f["id"]] for f in features if f["properties"]["parent"] == code]
        if not geo.coverage_is_valid(children) or not geo.coverage_union_all(children).equals(areas[code]):
            raise ValueError(f"Gaps or overlaps in {code}")
    if len(areas["VM"].geoms) != 2 or len(areas["PM"].interiors) != 1:
        raise ValueError("Check Vilnius and Panevėžys against the source")


if __name__ == "__main__":
    source, output = map(Path, sys.argv[1:])
    features = list(build(source))
    validate(features)
    data = {"type": "FeatureCollection", "features": features}
    output.write_text(json.dumps(data, ensure_ascii=False, separators=(",", ":")) + "\n", encoding="utf-8")
