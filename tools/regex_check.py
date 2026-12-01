"""Port of Config.TitleMatches / InferRemote to Python so the regexes in
config.json can be exercised without a .NET SDK. .NET and Python share the
same \\b, \\., ? and [] semantics for every pattern used here."""
import json, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
cfg = json.load(open(os.path.join(HERE, "..", "config.json")))
B = lambda k: [re.compile(p, re.I) for p in cfg[k]]
inc, sen, exc = B("titleIncludes"), B("seniorityPatterns"), B("titleExcludes")
rem, ons = B("remoteLocationPatterns"), B("onsiteLocationPatterns")
amb = B("ambiguousLocationPatterns")
locx = B("locationExcludes")
countries = {c.strip().lower() for c in cfg["allowedCountries"]}


def why(title):
    hit = [r.pattern for r in exc if r.search(title)]
    if hit:
        return False, "excluded by " + ", ".join(hit)
    if not any(r.search(title) for r in inc):
        return False, "no include matched"
    if cfg["titleRequiresSeniority"] and not any(r.search(title) for r in sen):
        return False, "no seniority token"
    return True, "kept"


def infer(loc):
    if not loc.strip():
        return "Unknown"
    if any(r.search(loc) for r in ons):
        return "Hybrid"
    if any(r.search(loc) for r in rem):
        return "Remote"
    if any(r.search(loc) for r in amb):
        return "Unknown"
    return "Onsite"


# (title, expected keep?)
TITLES = [
    ("Senior .NET Engineer", True),
    ("Senior C#/.NET Developer", True),
    ("Sr. Backend Engineer (C# / .NET)", True),
    ("Sr Software Engineer, .NET", True),
    ("Staff Software Engineer - Backend", True),
    ("Principal Software Engineer", True),
    ("Lead Backend Engineer (dotnet)", True),
    ("Software Architect, Platform", True),
    ("Senior Platform Engineer", True),
    ("Senior Backend Engineer, C#", True),
    ("Senior Software Engineer II", True),
    ("Senior Full Stack Engineer (.NET/React)", True),
    # should be dropped
    (".NET Developer", False),
    ("Junior .NET Developer", False),
    ("Jr. Software Engineer", False),
    ("Software Engineering Intern", False),
    ("Engineering Manager, Backend", False),
    ("Director of Engineering", False),
    ("Senior Frontend Engineer", False),
    ("Senior Front-End Engineer (React)", False),
    ("Senior Front End Engineer", False),
    ("Senior QA Automation Engineer", False),
    ("Senior SDET", False),
    ("Senior Mobile Engineer (iOS)", False),
    ("Technical Recruiter", False),
    ("Senior Account Executive, Sales", False),
    ("Senior Data Scientist", False),
    ("Senior Product Designer", False),
    # fixed after the first pass
    # "\bSales\b" no longer eats Salesforce by accident — it is excluded on purpose now.
    ("Senior Software Engineer - Salesforce", False),
    ("Staffing Coordinator", False),                   # "Staff" no longer a seniority token here
    ("Backend Engineer, Leadership Tools", False),     # "Lead" no longer a seniority token here
    ("Lead Backend Engineer", True),                   # ...but a real Lead still matches
    ("Staff Backend Engineer", True),
    # knowingly noisy: "Software Engineer" + seniority with no stack filter
    ("Senior Software Engineer (Java)", None),
    ("Senior Software Engineer, Golang", None),
    ("Senior Machine Learning Engineer", None),
    ("Senior Site Reliability Engineer", None),
    ("Senior Backend Engineer - Growth", None),
]

LOCS = [
    ("Remote - US", "Remote"),
    ("Remote (United States)", "Remote"),
    ("Remote, Anywhere", "Remote"),
    ("US Remote", "Remote"),
    ("Work From Home", "Remote"),
    ("Hybrid - Austin, TX", "Hybrid"),
    ("Austin, TX (Hybrid)", "Hybrid"),
    ("Onsite - New York", "Hybrid"),
    ("New York, NY", "Onsite"),
    ("Raleigh, North Carolina, United States", "Onsite"),
    ("", "Unknown"),
    # country-only: the commonest way a Greenhouse board lists a remote US role
    ("United States", "Unknown"),
    ("USA", "Unknown"),
    ("U.S.", "Unknown"),
    ("North America", "Unknown"),
    ("Multiple Locations", "Unknown"),
    # must NOT be swallowed by the ambiguous list
    ("Remote (United States)", "Remote"),
    ("Raleigh, North Carolina, United States", "Onsite"),
    ("Remote - Austin, TX (Hybrid)", "Hybrid"),
]

def keep(title, loc, country=""):
    """Mirror of Config.Keep. Returns (kept, reason)."""
    ok, reason = why(title)
    if not ok:
        return False, reason
    hit = [r.pattern for r in locx if r.search(loc)]
    if hit:
        return False, "location excluded by " + hit[0]
    if countries and country and country.strip().lower() not in countries:
        return False, f"country {country!r} not allowed"
    if not cfg["remoteOnly"]:
        return True, "kept"
    r = infer(loc)
    if r in ("Remote", "Unknown"):
        return True, f"kept ({r})"
    return False, f"{r}"


# (title, location, country, expected keep?) — country "" mimics Greenhouse
KEEPS = [
    # the real payoff: foreign roles correctly flagged remote by the platform
    ("Senior .NET Engineer", "Remote | United Kingdom", "", False),
    ("Senior Software Engineer", "South Africa - Remote", "ZA", False),
    ("Senior Backend Engineer", "Ontario, Canada | Remote", "", False),
    ("Senior Software Engineer", "India | Pune", "IN", False),
    ("Senior Platform Engineer", "Remote - Bengaluru", "", False),
    # US remote must survive all of it
    ("Senior .NET Engineer", "United States | Remote", "", True),
    ("Senior .NET Engineer", "US - Remote", "US", True),
    ("Senior Backend Engineer", "Denver, CO | Remote", "US", True),
    ("Senior Software Engineer", "Central United States | Remote", "", True),
    ("Senior Software Engineer", "United States", "United States", True),
    # the trap: "New England" is in Massachusetts, not the UK
    ("Senior Backend Engineer", "New England | Remote", "", True),
    # US onsite/hybrid still dropped for the right reason
    ("Senior .NET Engineer", "Boston, Massachusetts", "US", False),
    ("Senior .NET Engineer", "Toronto, ON | Hybrid", "", False),
    # title filter still runs first
    ("Senior Frontend Engineer", "United States | Remote", "US", False),
]

fails = 0
print("=== titles " + "=" * 60)
for t, want in TITLES:
    got, reason = why(t)
    if want is None:
        print(f"  ?  {t:48} -> {'KEEP' if got else 'drop':4}  ({reason})")
    else:
        ok = got == want
        fails += not ok
        print(f"  {'ok ' if ok else 'FAIL'} {t:48} -> {'KEEP' if got else 'drop':4}  ({reason})")

print("\n=== locations " + "=" * 57)
for l, want in LOCS:
    got = infer(l)
    if want is None:
        print(f"  ?  {repr(l):42} -> {got}")
    else:
        ok = got == want
        fails += not ok
        print(f"  {'ok ' if ok else 'FAIL'} {repr(l):42} -> {got:8} (want {want})")

print("\n=== full Keep(): title + location + country " + "=" * 23)
for t, l, c, want in KEEPS:
    got, reason = keep(t, l, c)
    ok = got == want
    fails += not ok
    label = f"{t[:34]:34} @ {l[:30]:30} [{c or '-':3}]"
    print(f"  {'ok ' if ok else 'FAIL'} {label} -> {'KEEP' if got else 'drop':4}  ({reason})")

print(f"\n{fails} failure(s)")
sys.exit(1 if fails else 0)
