"""Sample only the offline window_idle fixture in isolated test processes."""
from pathlib import Path
import os,sys,json,time,statistics,tempfile,subprocess
import psutil
root=Path(__file__).resolve().parents[1]
def exe_path():
    cmd=["cargo","test","--locked","--offline","--release","--bin","codex-usage","--no-run","--message-format=json"]
    events=[json.loads(line) for line in subprocess.check_output(cmd,cwd=root).splitlines()]
    return Path(next(e['executable'] for e in events if e.get('executable') and e.get('profile',{}).get('test')))
def measure(exe,mode):
    env=dict(os.environ,USAGE_BENCH_MODE=mode)
    cmd=[exe,"scenarios::window_idle","--exact","--ignored","--nocapture"]
    with subprocess.Popen(cmd,env=env,cwd=root,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,
                          creationflags=subprocess.CREATE_NO_WINDOW) as p:
        for line in p.stdout:
            if b'MEASURE_BEGIN' in line:break
        else:raise RuntimeError('test did not start')
        info=psutil.Process(p.pid)
        active=mode=='cycles'
        t=time.monotonic()
        c0=info.cpu_times()
        measurements=[]
        while p.poll() is None:
            try:
                mem=info.memory_info()
                c=info.cpu_times()
                measurements.append([round(time.monotonic()-t,3),round(mem.private/1048576,3),info.num_handles(),c.user+c.system-c0.user-c0.system])
            except psutil.NoSuchProcess:break
            try:p.wait(.075 if active else 1.0)
            except subprocess.TimeoutExpired:pass
        report=p.stdout.read()
        if p.returncode or b"MEASURE_END" not in report:raise RuntimeError(report[-500:])
    subset=measurements if active else [x for x in measurements if 60<=x[0]<120]
    if not subset:raise RuntimeError('no samples')
    last=measurements[-1]
    return dict(mode=mode,seconds=last[0],samples=len(subset),median_private=statistics.median(x[1] for x in subset),
                max_private=max(x[1] for x in subset),min_handles=min(x[2] for x in subset),max_handles=max(x[2] for x in subset),
                host_cpu_percent=round(last[3]*100/max(.001,last[0])/int(psutil.cpu_count()),4),history=measurements)
if __name__=="__main__":
    from concurrent.futures import ThreadPoolExecutor
    import shutil
    binary=exe_path()
    folder=root/'results'
    folder.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=root/'qa',prefix='smoke-') as d,ThreadPoolExecutor(max_workers=4) as pool:
        exe=Path(d)/'synthetic.exe'
        shutil.copyfile(binary,exe)
        for d in pool.map(lambda mode:measure(exe,mode),["cycles","main","mini","tray"]):
            (folder/('idle-'+d["mode"]+'.json')).write_text(json.dumps(d),'utf8')
            print({k:v for k,v in d.items() if k!='history'},flush=True)
