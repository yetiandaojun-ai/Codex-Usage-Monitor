"""Create synthetic session files ONLY below this test directory."""
from pathlib import Path
from datetime import timedelta,timezone,datetime
import json
qa=Path(__file__).resolve().parent
home=qa/'fixture'
logs=home/'sessions'
if logs.resolve()!=logs or not logs.is_relative_to(qa):
    raise RuntimeError("Fixture directory must stay inside qa")
logs.mkdir(parents=True,exist_ok=True)
now=datetime.now(timezone(timedelta(hours=8))).replace(microsecond=0)
last=now-timedelta(seconds=18)
reset=int((now+timedelta(days=4,hours=3)).timestamp())
def event(f,t,kind,payload):
    f.write(json.dumps(dict(timestamp=t.isoformat(),type=kind,payload=payload))+"\n")
for days in range(34,-1,-1):
    t=now-timedelta(days=days)
    count=[1208,838,1580,578,946,1027,652,908,122,924,713][days%11]
    sample=logs/f"sample-{days}.jsonl"
    if sample.resolve()!=sample or sample.exists() and (not sample.is_file() or sample.stat().st_nlink!=1):
        raise RuntimeError("Refusing to overwrite a linked fixture")
    with sample.open('w',encoding="utf8",newline="\n") as f:
        event(f,t,'session_meta',dict(id=f'test-{days}'))
        for j in range(count):
            n=120000+j*17+days*200
            when=last-timedelta(days=days,milliseconds=(count-j)*(1050 if days==0 else 2))
            event(f,when,'token_usage_record',dict(model="gpt-6.3-astra",response_id=f"r-{days}-{j}",usage=dict(input_tokens=n,cached_input_tokens=n-1221-j%120,output_tokens=311+j%44,reasoning_output_tokens=35)))
            window=reset-604800*((days+4)//7)
            if window<=when.timestamp():window+=604800
            if window-604800>when.timestamp():window-=604800
            event(f,when,'event_msg',dict(type='token_count',rate_limits=dict(plan_type='pro',limit_id='codex',primary=dict(window_minutes=10080,resets_at=window,used_percent=36+j//115 if days==0 else 7+(6-days%7)*6+(j*5//count)))))


# Display names for synthetic sessions only. No real session metadata is copied.
index=home/'session_index.jsonl'
if index.resolve()!=index or index.exists() and (index.stat().st_nlink!=1 or not index.is_file()):
    raise RuntimeError("Refusing to write a linked test index")
titles=["优化用量助手的增量同步","检查预测结果与缓存统计","调整悬浮窗布局","整理每周用量报告","离线回归测试","完善键盘导航","核对数据库性能","复查界面适配","处理跨周期记录"]
with index.open('w',encoding='utf8') as f:
    for i in range(35):
        f.write(json.dumps(dict(id=f"test-{i}",thread_name=titles[i] if i<len(titles) else f"本机测试会话 {i}",updated_at=now.isoformat()))+"\n")
