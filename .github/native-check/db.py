import sqlite3,sys,json
c=sqlite3.connect('file:%s?mode=ro'%sys.argv[1].replace('\\','/'),uri=True); c.row_factory=sqlite3.Row
q=sys.argv[2]
print(json.dumps([dict(r) for r in c.execute(q)],default=str,ensure_ascii=True))
