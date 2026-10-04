"""Create GitHub repo + Vercel project, set env, deploy. Idempotent-ish. Run steps: python scripts/deploy.py repo|project|env|deploy|status"""
import sys, os, json, time, subprocess
sys.path.insert(0, os.path.dirname(__file__))
from api import call

OWNER, REPO, PROJECT = 'Mangeloco', 'iptv-player', 'iptv-player'
TEAM = 'team_ZMhYmCHtY37o5K67Wrh6SENz'
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
STATE = os.path.join(ROOT, 'scripts', '_deploy.local.json')
state = json.load(open(STATE)) if os.path.exists(STATE) else {}
def save(): json.dump(state, open(STATE, 'w'), indent=1)

def env_file():
    d = {}
    for line in open(os.path.join(ROOT, '.env.local'), encoding='utf-8'):
        line = line.rstrip('\n')
        if '=' in line and not line.startswith('#'):
            k, v = line.split('=', 1); d[k] = v
    return d

step = sys.argv[1] if len(sys.argv) > 1 else 'status'

if step == 'repo':
    s, b = call('gh', 'GET', f'/repos/{OWNER}/{REPO}')
    if s == 200: print('repo exists', b['id'])
    else:
        s, b = call('gh', 'POST', '/user/repos', {'name': REPO, 'private': True, 'auto_init': False, 'description': 'ZEZO Recruit ??? candidate catalogue'})
        print('create repo', s, b.get('id') if isinstance(b, dict) else b)
    state['repoId'] = b['id']; save()

elif step == 'project':
    s, b = call('vc', 'GET', f'/v9/projects/{PROJECT}?teamId={TEAM}')
    if s == 200: print('project exists', b['id'])
    else:
        s, b = call('vc', 'POST', f'/v10/projects?teamId={TEAM}', {'name': PROJECT, 'framework': 'nextjs', 'gitRepository': {'type': 'github', 'repo': f'{OWNER}/{REPO}'}})
        print('create project', s, b.get('id') if isinstance(b, dict) else b, (b.get('link') or {}).get('type') if isinstance(b, dict) else '')
    state['projectId'] = b['id']; save()

elif step == 'env':
    e = env_file()
    keys = ['USER_HASHES', 'SESSION_SECRET', 'GOOGLE_SERVICE_ACCOUNT_B64', 'RECRUIT_SHEET_ID']
    payload = [{'key': k, 'value': e[k], 'type': 'encrypted', 'target': ['production', 'preview']} for k in keys if k in e]
    assert all('***' not in p['value'] for p in payload), 'redacted value detected'
    s, b = call('vc', 'POST', f"/v10/projects/{state['projectId']}/env?teamId={TEAM}&upsert=true", payload)
    print('env', s, 'created', len(b.get('created', [])) if isinstance(b, dict) else b, 'failed', b.get('failed') if isinstance(b, dict) else '')

elif step == 'deploy':
    s, b = call('vc', 'POST', f'/v13/deployments?teamId={TEAM}&forceNew=1', {'name': PROJECT, 'project': state['projectId'], 'target': 'production', 'gitSource': {'type': 'github', 'repoId': state['repoId'], 'ref': 'main'}})
    print('deploy', s, b.get('id') if isinstance(b, dict) else b, b.get('readyState') if isinstance(b, dict) else '')
    if s not in (200, 201): sys.exit(1)
    dpl = b['id']
    for _ in range(40):
        time.sleep(15)
        s, b = call('vc', 'GET', f'/v13/deployments/{dpl}?teamId={TEAM}')
        st = b.get('readyState'); print(' ', st)
        if st in ('READY', 'ERROR', 'CANCELED'): break
    print('alias', b.get('alias'), 'url', b.get('url'))
    state['lastDeployment'] = dpl; state['alias'] = b.get('alias'); save()

elif step == 'status':
    s, b = call('vc', 'GET', f"/v6/deployments?projectId={state.get('projectId')}&teamId={TEAM}&limit=3")
    for d in (b.get('deployments') or []): print(d.get('readyState'), d.get('url'), (d.get('meta') or {}).get('githubCommitSha', '')[:7], d.get('source'))
