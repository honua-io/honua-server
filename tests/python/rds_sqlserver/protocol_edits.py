"""Exercise a disposable RDS publication through the running Native AOT server."""
import json
import os
import re
import sys
import xml.etree.ElementTree as ET
from urllib.error import HTTPError
from urllib.parse import quote, urlencode
from urllib.request import Request, urlopen

from private_fixture import observer


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def assert_redacted(data):
    require(os.environ["HONUA_RDS_EDIT_CANARY"].encode() not in data, "SQL parameter value present in diagnostics")
    for key in ("HONUA_RDS_APP_SECRET_ARN", "HONUA_RDS_API_TOKEN"):
        if secret := os.environ.get(key):
            require(secret.encode() not in data, f"Sensitive {key} value present in diagnostics")
    require(not re.search(rb"(?:password|pwd|user id|data source)\s*=|@[vp]\d+\b", data, re.I),
            "Connection string or SQL parameter present in diagnostics")


def request(path, data, content_type):
    headers = {"Content-Type": content_type}
    if token := os.environ.get("HONUA_RDS_API_TOKEN"):
        headers["Authorization"] = "Bearer " + token
    req = Request("http://127.0.0.1:18081" + path, data=data, headers=headers)
    try:
        response = urlopen(req, timeout=45)
    except HTTPError as error:
        response = error
    with response:
        require(response.status < 500, f"{path} returned HTTP {response.status}")
        body = response.read()
        if response.status >= 400:
            assert_redacted(body)
        return response.status, body


def geoservices(operations):
    form = {"f": "json", "rollbackOnFailure": "true"}
    keys = {"create": "adds", "update": "updates", "delete": "deletes"}
    items = {}
    for kind, oid, properties in operations:
        row = {**properties}
        if oid is not None:
            row["objectid"] = oid
        items.setdefault(keys[kind], []).append(oid if kind == "delete" else {"attributes": row})
    form.update({key: json.dumps(value) for key, value in items.items()})
    status, result = geo_request("applyEdits", form)
    if "error" in result:
        require(result["error"]["code"] in (400, 403, 404, 409, 422), "unexpected GeoServices error")
        return False
    keys = {"adds": "addResults", "updates": "updateResults", "deletes": "deleteResults"}
    return status == 200 and all(len(result[keys[k]]) == len(rows)
                                 and all(r["success"] for r in result[keys[k]]) for k, rows in items.items())


def geo_request(operation, form):
    service = quote(os.environ["HONUA_RDS_SERVICE"], safe="")
    layer = int(os.environ["HONUA_RDS_LAYER"])
    status, body = request(f"/rest/services/{service}/FeatureServer/{layer}/{operation}",
                           urlencode(form).encode(), "application/x-www-form-urlencoded")
    assert_redacted(body)
    return status, json.loads(body)


def ogc(operations):
    batch = []
    for kind, oid, properties in operations:
        op = {"type": kind}
        if oid is not None:
            op["featureId"] = str(oid)
        if kind != "delete":
            op["feature"] = {"type": "Feature", "geometry": None, "properties": properties}
        batch.append(op)
    path = "/ogc/features/collections/" + quote(os.environ["HONUA_RDS_COLLECTION"], safe="") + "/items/batch"
    status, body = request(path, json.dumps({"operations": batch}).encode(), "application/json")
    assert_redacted(body)
    result = json.loads(body)
    if "results" not in result:
        require(status in (400, 403, 404, 409, 422), "unexpected OGC error")
        return False
    return (not result["hasErrors"] and result["successCount"] == len(batch)
            and len(result["results"]) == len(batch) and all(r["isSuccess"] for r in result["results"]))


def wfs(operations):
    typename = os.environ["HONUA_RDS_WFS_TYPE"]
    prefix = os.environ["HONUA_RDS_SERVICE"]
    require(re.fullmatch(r"[a-zA-Z_][a-zA-Z0-9_.-]*", typename), "invalid WFS local name")
    require(re.fullmatch(r"[a-zA-Z_][a-zA-Z0-9_.-]*", prefix), "invalid WFS namespace prefix")
    xml = ET.Element("wfs:Transaction", {"service": "WFS", "version": "2.0.0", "rollbackOnFailure": "true",
                     "xmlns:wfs": "http://www.opengis.net/wfs/2.0", "xmlns:fes": "http://www.opengis.net/fes/2.0",
                     f"xmlns:{prefix}": f"http://honua.io/wfs/{prefix}"})
    counts = {"create": 0, "update": 0, "delete": 0}
    for kind, oid, properties in operations:
        counts[kind] += 1
        if kind == "create":
            feature = ET.SubElement(ET.SubElement(xml, "wfs:Insert"), f"{prefix}:{typename}")
            for field, value in properties.items():
                ET.SubElement(feature, f"{prefix}:{field}").text = value
        else:
            action = ET.SubElement(xml, "wfs:" + kind.capitalize(), {"typeName": f"{prefix}:{typename}"})
            for field, value in properties.items():
                prop = ET.SubElement(action, "wfs:Property")
                ET.SubElement(prop, "wfs:ValueReference").text = field
                ET.SubElement(prop, "wfs:Value").text = value
            ET.SubElement(ET.SubElement(action, "fes:Filter"), "fes:ResourceId", {"rid": f"{prefix}.{typename}.{oid}"})
    status, body = request("/wfs", ET.tostring(xml), "application/xml")
    assert_redacted(body)
    root = ET.fromstring(body)
    if root.tag.endswith("ExceptionReport"):
        return False
    require(root.tag.endswith("TransactionResponse"), "unexpected WFS response")
    totals = {"create": "totalInserted", "update": "totalUpdated", "delete": "totalDeleted"}
    return status == 200 and all(int(root.findtext(".//{*}" + totals[k], "0")) == n for k, n in counts.items())


def check_filtered_delete(row, stored, hidden):
    target, survivor = row("filtered"), row("survivor")
    require(geoservices([("create", None, target), ("create", None, survivor)]), "filtered delete setup failed")
    expected = stored()
    require(survivor["name"] in expected, "unselected visible row missing from fixture")
    visible, _ = expected.pop(target["name"])
    status, result = geo_request("deleteFeatures", {"f": "json", "where": f"objectid IN ({visible},{hidden})"})
    require(status == 200 and [(r["objectId"], r["success"]) for r in result["deleteResults"]] == [(visible, True)],
            "filtered delete returned unexpected rows")
    require(stored() == expected, "filtered delete changed a hidden or unselected row")


def exercise(db, protocol):
    tag = "gate" + os.environ["HONUA_RDS_EDIT_CANARY"] + protocol.__name__
    table = "dbo.honua_rds_edits"
    def row(name, scope="visible"):
        return {"scope": scope, "name": tag + name}

    def stored():
        return {name: (int(oid), scope) for oid, name, scope in db.execute(
            f"SELECT objectid, name, scope FROM {table} WHERE name LIKE ?", tag + "%")}

    try:
        db.execute(f"INSERT INTO {table} (scope,name) VALUES ('hidden',?)", tag + "hidden")
        hidden = stored()[tag + "hidden"][0]
        require(protocol([("create", None, row("first"))]), "visible create failed")
        oid = stored()[tag + "first"][0]
        require(protocol([("update", oid, row("updated"))]), "visible update failed")
        baseline = {tag + "updated": (oid, "visible"), tag + "hidden": (hidden, "hidden")}
        require(stored() == baseline, "visible update did not persist on RDS")
        for ops in [
            [("update", hidden, row("intrusion"))],
            [("create", None, row("x" * 100))],
            [("delete", hidden, {})],
            [("update", oid, row("escape", "hidden"))],
            [("create", None, row("uppercase", "VISIBLE"))],
            [("update", oid, row("padded", "visible "))],
            [("create", None, row("rolledback")), ("create", None, row("denied", "hidden"))],
        ]:
            require(not protocol(ops), "protocol reported a denied edit as successful")
            require(stored() == baseline, "denied transaction changed RDS rows")
        require(protocol([("delete", oid, {})]), "visible delete failed")
        require(stored() == {tag + "hidden": (hidden, "hidden")}, "delete affected the wrong rows")
        if protocol is geoservices:
            check_filtered_delete(row, stored, hidden)
        print(protocol.__name__ + " CRUD, visibility and rollback passed", flush=True)
    finally:
        db.execute(f"DELETE FROM {table} WHERE name LIKE ?", tag + "%")


if __name__ == "__main__":
    from contextlib import closing
    import pyodbc
    try:
        with closing(observer()) as connection, closing(connection.cursor()) as cursor:
            for adapter in (geoservices, ogc, wfs):
                exercise(cursor, adapter)
    except pyodbc.Error:
        sys.exit("Database observer operation failed")
