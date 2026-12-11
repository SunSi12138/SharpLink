import json
import pathlib
import sys
def collect(path):
    rows = []
    for line in pathlib.Path(path).read_text().splitlines():
        if line.startswith("RETRY_LAYOUT "):
            rows.append(json.loads(line.removeprefix("RETRY_LAYOUT ")))
    return rows
a, b = (collect(p) for p in sys.argv[1:])
assert len(a) == len(b) == 2
for baseline,candidate in zip(a,b):
    assert (baseline["Request"],baseline["Response"],baseline["Size"]) == (candidate["Request"],candidate["Response"],candidate["Size"]), (baseline,candidate)
    old=baseline["Fields"]; new=candidate["Fields"]
    removed=set(old)-set(new); added=set(new)-set(old)
    assert removed == {"generation"} and added == {"metricIdentity"}, (old,new)
    assert all(old[key] == new[key] for key in set(old)-removed), (old,new)
    assert old["generation"].endswith("ClientRetryGeneration") and new["metricIdentity"].endswith("RpcMetricIdentity"), (old,new)
    print(json.dumps({"pair":[baseline["Request"],baseline["Response"]],"bytes":baseline["Size"],"fieldRemoved":old["generation"],"fieldAdded":new["metricIdentity"],"fields":len(new)}))
