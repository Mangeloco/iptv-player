r"""Poll the Release workflow run for a tag until it finishes, then list the release assets.
   python scripts\watch_release.py v2.1.0 [max_minutes]"""
import sys, os, time
sys.path.insert(0, os.path.dirname(__file__))
from api import call

tag = sys.argv[1]
max_min = float(sys.argv[2]) if len(sys.argv) > 2 else 20
R = '/repos/Mangeloco/iptv-player'
deadline = time.time() + max_min * 60
run = None
while time.time() < deadline:
    s, b = call('gh', 'GET', f'{R}/actions/runs?event=push&per_page=10')
    runs = [r for r in (b.get('workflow_runs') or []) if r.get('head_branch') == tag]
    if runs:
        run = runs[0]
        print(f"run {run['id']} {run['status']} {run.get('conclusion')} {run['html_url']}", flush=True)
        if run['status'] == 'completed':
            break
    else:
        print('waiting for run to appear...', flush=True)
    time.sleep(20)

if run and run.get('conclusion') != 'success':
    s, j = call('gh', 'GET', f"{R}/actions/runs/{run['id']}/jobs")
    for job in j.get('jobs', []):
        print('job', job['name'], job['conclusion'])
        for st in job.get('steps', []):
            if st.get('conclusion') not in (None, 'success', 'skipped'):
                print('   FAILED STEP:', st['name'], st['conclusion'])
    sys.exit(1)

s, rel = call('gh', 'GET', f'{R}/releases/tags/{tag}')
print('release', s, rel.get('name'), rel.get('html_url'))
for a in rel.get('assets', []):
    print(f"  {a['name']}  {a['size']/1e6:.1f} MB  {a['browser_download_url']}")
