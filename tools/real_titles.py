"""Real (title, location) pairs pulled live from the boards in companies.csv on
2026-10-12, restricted to the engineering-relevant decision boundary plus a sample
of the noise the filter has to reject. This is the calibration set — invented titles
tell you whether a regex compiles; these tell you whether the filter is any good.

want: True  = this row should be surfaced
      False = correctly rejected
"""

CASES = [
    # ---------------- genuinely worth seeing (senior, remote, US, backend-ish)
    ("Senior Software Engineer, Card Authorization", "Remote", True),
    ("Senior Software Engineer, Processing", "Remote", True),
    ("Senior Software Engineer, Product Platform", "Remote", True),
    ("Senior Software Engineer, Web", "Remote", True),
    ("Staff Software Engineer, Product", "Remote", True),
    ("Staff Platform Engineer", "United States", True),

    # ---------------- titles the include list MISSES today (bare "Engineer")
    # All NYC-onsite at Betterment so they'd drop on location anyway, but the title
    # test must pass or the same title at a remote shop is invisible.
    ("Staff Engineer", "Remote - US", True),
    ("Sr. Staff Engineer", "Remote - US", True),
    ("Senior Engineer", "United States | Remote", True),
    ("Sr. Software Engineer", "Remote - US", True),
    ("Senior .NET Developer", "Remote", True),
    ("Senior Backend Developer", "US - Remote", True),
    (".NET Application and Solutions Architect - Assistant Vice President", "Remote - United States", True),

    # ---------------- correctly rejected: right title, wrong place
    ("Sr. Software Engineer", "Betterment HQ - New York City", False),
    ("Staff Engineer", "Betterment HQ - New York City", False),
    ("Staff Software Engineer", "Alpharetta, GA - Hybrid", False),
    ("Software Engineer III", "Alpharetta, GA - Hybrid", False),
    ("Senior Software Engineer", "Burlington, MA | Hybrid", False),
    ("Software Architect, SaaS Platform", "Toronto, ON | Hybrid", False),
    ("Senior Software Engineer, Product", "New York City", False),
    ("Senior Software Engineer II, KYC", "Toronto, Ontario, Canada; Waterloo, Ontario, Canada", False),
    ("Senior Software Engineer II", "London, London, United Kingdom", False),
    ("Sr. Software Engineer", "Hyderabad, India", False),
    ("Senior Software Engineer, Test", "Bangalore, India", False),
    ("Staff Software Engineer", "Hyderabad, India", False),
    ("Senior Fullstack Engineer", "Bangalore, India", False),
    ("Backend Engineer Scala - Assistant Vice President", "New York, New York, United States", False),
    ("Scala Backend Software Engineer - Vice President", "Salt Lake City, Utah, United States", False),

    # ---------------- correctly rejected: adjacent engineering, not his lane
    ("Senior DevOps Engineer", "Canada - Remote", False),
    ("Senior DevOps/MLOps", "Vancouver, British Columbia, Canada", False),
    ("Intermediate/Senior DevOps, Site Reliability (Linux)", "Vancouver, British Columbia, Canada", False),
    ("Senior Infrastructure Engineer", "United States", False),
    ("Senior Data Platform Engineer", "New York, New York", False),
    ("Senior Network Automation Engineer", "United States | Remote", False),
    ("Senior Analytics Engineer", "New York City", False),
    ("Senior Machine Learning Engineer", "New York City", False),
    ("Senior Cloud Security Engineer", "New York City", False),
    ("Principal Security Engineer", "Bangalore, India", False),
    ("AI Engineer", "Burlington, MA | Hybrid", False),
    ("Senior AI Engineer, Post-Training", "San Francisco, CA; New York City, NY", False),
    ("Site Reliability Engineer - Vice President", "Salt Lake City, Utah, United States", False),
    ("Staff Software Engineer, Query Engine [Rust]", "United States", False),
    ("Senior Software Engineer (Salesforce)", "India", False),
    ("Senior Software Engineer II, Frontend Platform", "New York City", False),
    ("Senior Solutions Engineer", "Remote, United States", False),
    ("Senior Technical Support Engineer", "Remote", False),
    ("Senior Sales Engineer, AI Data Solutions", "United States", False),
    ("Senior Software Developer in Test (SDET)", "Halifax, Nova Scotia, Canada", False),
    ("Python Software Developer in Test - Assistant Vice President", "Salt Lake City, Utah, United States", False),
    ("Senior QA Engineer 1", "Hyderabad, India | Hybrid", False),
    ("Lead Python Engineer and Developer - Vice President", "Stamford, Connecticut, United States", False),

    # ---------------- SQL Server / database roles. In scope even with no .NET in
    # the title: C#/.NET and SQL Server are both strong for him and plenty of good roles
    # are database-side only. Before 2026-10-12 the include list had no SQL, Database or
    # DBA term at all, so 11 of these 27 were dropped silently — only the ones containing
    # the word "Developer" survived, by accident.
    ("Senior SQL Server Developer", "Remote - US", True),
    ("Senior Database Engineer", "United States | Remote", True),
    ("Staff Database Engineer", "Remote", True),
    ("Principal Database Engineer", "Remote, USA", True),
    ("Senior Database Administrator", "US - Remote", True),
    ("Senior SQL Server DBA", "Remote", True),
    ("Lead Database Administrator", "Remote - United States", True),
    ("Senior DBA", "Remote", True),
    ("Senior Database Architect", "United States", True),
    ("Database Architect", "Remote", True),              # "Architect" is itself a seniority token
    ("Senior SQL Engineer", "Remote", True),
    ("Senior T-SQL Developer", "Remote", True),
    ("Senior SSIS Developer", "US - Remote", True),
    ("Senior Report Developer (SSRS)", "Remote", True),
    ("Senior Data Warehouse Developer", "Remote", True),
    ("Senior ETL Developer", "Remote", True),
    ("Senior BI Developer", "Remote", True),
    ("Senior Database Analyst", "Remote", True),         # narrowed the bare "Analyst" exclude for this
    ("Senior Software Engineer - SQL Server", "Remote", True),
    ("Senior Performance Engineer - SQL Server", "Remote", True),
    ("Senior MSSQL Developer", "Remote", True),
    # \bSQL\b must NOT fire on these — they are different databases entirely
    ("Senior NoSQL Engineer", "Remote", False),
    ("Senior PostgreSQL Engineer", "Remote", False),
    ("Senior GraphQL Engineer", "Remote", False),
    # no seniority token, but in scope: database roles are wanted without .NET or a
    # seniority word (re-labeled True 2026-12-01; titleRequiresSeniority is false)
    ("Database Administrator", "Remote", True),
    ("SQL Server DBA", "Remote", True),

    # ---------------- pending exclude decisions (see CLAUDE.md). NOT pulled live —
    # added by hand 2026-12-01 so the cost of each broad exclude shows up as a miss.
    ("Integration Solutions Engineer", "Remote - US", True),   # blocked by "Solutions? Engineer"
    ("API Security Engineer", "Remote - US", True),            # blocked by "Security"
    ("API Infrastructure Engineer", "Remote - US", True),      # blocked by "Infrastructure"
    ("Senior Security Engineer", "Remote - US", False),        # remote US pure-security role: noise

    # ---------------- correctly rejected: not engineering at all
    ("Senior Customer Success Manager", "New York, New York, United States", False),
    ("Senior Account Executive, Enterprise", "Milan, Italy", False),
    ("Senior Commercial Counsel, Revenue", "Remote Based - US", False),
    ("Senior Consultant", "Remote Based - US", False),
    ("Sr. Consultant", "Remote Based - US", False),
    ("Sr. Project Manager", "Remote Based - US", False),
    ("Senior Product Manager, Payments Strategy & Growth", "Remote Based - US", False),
    ("Senior Technical Program Manager", "Remote US", False),
    ("Staff Business Analyst", "Remote US", False),
    ("Senior Director, Performance Marketing", "Remote US", False),
    ("Principal Product Manager", "Remote US", False),
    ("Principal Data Analyst", "Bangalore, India", False),
    ("Senior Compensation Specialist", "USA - Remote", False),
    ("Senior Strategic Solutions Architect", "US - Remote", False),
    ("Technical Solution Lead", "US - Remote", False),
    ("Head of AI Strategy & Operations", "Remote Based - US", False),
    ("Director, Revenue Marketing", "Remote, United States", False),
    ("Senior Manager, People Ops & Total Rewards", "United States | Remote", False),
    ("Strategic Account Executive (Denver)", "Denver, CO | Remote", False),
    ("Principal Application Security Specialist", "Vancouver, British Columbia, Canada", False),
    ("Can't find the role you're looking for?", "Canada", False),
    ("Interested in Applying?", "New York, New York, United States", False),

    # ---------------- the data-engineering lane, added 2026-12-03
    # Real rows read off FanDuel's board (now in companies.csv) plus the three
    # bare remote shapes. EVERY data-engineering title drops today: "Data
    # Engineer" matches no include at all, and Analytics/Data Platform/Data
    # Infrastructure are actively EXCLUDED. These rows make that measurable
    # instead of invisible -- grade.py will report them as misses until the
    # filter changes, which is the point.
    ("Data Engineer", "Remote - US", True),
    ("Senior Data Engineer", "Remote", True),
    ("Staff Data Engineer", "Remote - US", True),
    # Already passes on the \bAPIs?\b include -- here to pin that it keeps passing.
    ("Data API Engineer", "Remote - US", True),

    # Real FanDuel rows. All onsite or UK so they drop on LOCATION regardless,
    # but the title has to survive or the same title at a remote shop is invisible.
    ("Data Engineer", "Atlanta Office, Atlanta, Georgia, United States", False),
    ("Analytics Engineer", "Jersey City Office, Jersey City, New Jersey, United States", False),
    ("Data Platform Engineer", "Edinburgh Office, Edinburgh, Scotland, United Kingdom", False),
    ("Data API Engineer", "Edinburgh Office, Edinburgh, Scotland, United Kingdom", False),
    ("Quantitative Software Engineer", "Jersey City Office, Jersey City, New Jersey, United States", False),
    ("Data Engineering Manager", "Edinburgh / Hybrid, Edinburgh Office", False),
    ("Infrastructure Engineering Director", "Atlanta, Atlanta Office, New York City", False),

    # Labelled True 2026-12-03. These are no longer hypothetical: PrizePicks has
    # "Data Platform Engineer @ Remote" live right now, found in the harvest. Both
    # are blocked by ACTIVE excludes rather than by a missing include, so they stay
    # misses until those excludes change -- which is the decision they exist to force.
    ("Data Platform Engineer", "Remote - US", True),
    ("Analytics Engineer", "Remote - US", True),
]
