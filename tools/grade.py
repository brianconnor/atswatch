import sys, os; sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import json, os, re, sys
from real_titles import CASES
HERE = os.path.dirname(os.path.abspath(__file__))
cfg = json.load(open(os.path.join(HERE, "..", "config.json")))
B = lambda k: [re.compile(p, re.I) for p in cfg.get(k, [])]
inc, sen, exc = B("titleIncludes"), B("seniorityPatterns"), B("titleExcludes")
rem, ons, amb, locx = B("remoteLocationPatterns"), B("onsiteLocationPatterns"), B("ambiguousLocationPatterns"), B("locationExcludes")

def infer(loc):
    if not loc.strip(): return "Unknown"
    if any(r.search(loc) for r in ons): return "Hybrid"
    if any(r.search(loc) for r in rem): return "Remote"
    if any(r.search(loc) for r in amb): return "Unknown"
    return "Onsite"

def keep(t, l):
    h=[r.pattern for r in exc if r.search(t)]
    if h: return False, "excl:"+h[0]
    if not any(r.search(t) for r in inc): return False, "no-include"
    if cfg["titleRequiresSeniority"] and not any(r.search(t) for r in sen): return False, "no-seniority"
    h=[r.pattern for r in locx if r.search(l)]
    if h: return False, "loc-excl:"+h[0]
    r=infer(l)
    return (True,"keep") if r in ("Remote","Unknown") else (False,r.lower())

tp=fp=tn=fn=0; rows=[]
for t,l,want in CASES:
    got,why_=keep(t,l)
    if want and got: tp+=1
    elif want and not got: fn+=1; rows.append(("MISS ",t,l,why_))
    elif not want and got: fp+=1; rows.append(("FALSE",t,l,why_))
    else: tn+=1
for tag,t,l,w in rows: print(f"  {tag} {t[:52]:52} @ {l[:34]:34} {w}")
print(f"\n  kept-correct {tp}  missed {fn}  false-positives {fp}  rejected-correct {tn}")
print(f"  recall {tp}/{tp+fn}   precision {tp}/{tp+fp}" if tp+fp else "")
