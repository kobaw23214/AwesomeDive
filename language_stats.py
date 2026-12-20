"""Count hand-written runtime sources in a released client zip, not the gateway or tests."""
import collections
import csv
from pathlib import Path, PurePosixPath
import sys
from zipfile import ZipFile

def rows(archive):
    lang = {'.rs':'Rust','.go':'Go','.ts':'TypeScript','.js':'JavaScript','.css':'CSS','.vue':'Vue','.cs':'C#','.xaml':'XAML','.html':'HTML'}
    for file in archive.namelist():
        path = PurePosixPath(file)
        if not path.parts or path.parts[0]!='AwesomeDive' or len(path.parts)<3: continue
        name = path.name
        rel = path.relative_to('AwesomeDive')
        if rel.parts[0] not in ('connect','windows-client','host','engine','voice','desktop','ui'): continue
        if set(rel.parts).intersection({'tests','installer','build','examples','target','dist','node_modules','vendor','fixtures','generated','gen'}): continue
        if name in ('build.rs','vite.config.ts') or name.endswith('_test.go') or '.test.' in name or path.suffix not in lang: continue
        data=archive.read(file)
        yield (str(rel),lang[path.suffix],sum(bool(x.strip()) for x in data.decode('utf-8-sig').splitlines()),len(data))

if __name__=='__main__':
    with ZipFile(sys.argv[1]) as archive:
        files=sorted(rows(archive))
    with Path(sys.argv[2]).open('w',encoding='utf-8-sig',newline='') as f:
        w=csv.writer(f)
        w.writerow(['源码文件','语言','非空行数（含注释）','字节'])
        w.writerows(files)
    for i in (2,3):
        totals=collections.Counter()
        for row in files: totals[row[1]]+=row[i]
        print(len(files),totals.total(),[(k,v,round(v*100/totals.total(),2)) for k,v in totals.most_common()])
