"""curl.exe helper for GitHub / Vercel through the OpenClaw egress proxy.
Usage (python): from api import call; status, body = call('gh', 'GET', '/user')
Never prints tokens. Bodies go through a temp file (PowerShell quoting)."""
import os, json, subprocess, tempfile

BASES = {'gh': 'https://api.github.com', 'vc': 'https://api.vercel.com'}
TOKENS = {'gh': 'GITHUB_PAT_MANGELOCO', 'vc': 'VERCEL_TOKEN_ZEZO'}

def call(svc, method, path, body=None, raw=False):
    token = os.environ[TOKENS[svc]]
    url = BASES[svc] + path
    cmd = ['curl.exe', '-sS', '--ssl-no-revoke', '--cacert', os.environ['CURL_CA_BUNDLE'], '-x', os.environ['HTTPS_PROXY'],
           '-X', method, '-H', f'Authorization: Bearer {token}', '-H', 'Accept: application/vnd.github+json' if svc == 'gh' else 'Accept: application/json',
           '-H', 'Content-Type: application/json', '-H', 'User-Agent: iptv-player-deploy', '-w', '\n__STATUS__:%{http_code}']
    tmp = None
    if body is not None:
        tmp = tempfile.NamedTemporaryFile('w', suffix='.json', delete=False, encoding='utf-8'); json.dump(body, tmp); tmp.close()
        cmd += ['--data-binary', '@' + tmp.name]
    cmd.append(url)
    out = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8').stdout
    if tmp: os.unlink(tmp.name)
    body_txt, _, status = out.rpartition('\n__STATUS__:')
    try: parsed = json.loads(body_txt) if body_txt.strip() and not raw else body_txt
    except Exception: parsed = body_txt
    return int(status or 0), parsed

if __name__ == '__main__':
    s, b = call('gh', 'GET', '/user'); print('github', s, b.get('login') if isinstance(b, dict) else b[:100])
    s, b = call('vc', 'GET', '/v2/user'); print('vercel', s, (b.get('user') or {}).get('username') if isinstance(b, dict) else b[:100])
    s, b = call('vc', 'GET', '/v2/teams/team_ZMhYmCHtY37o5K67Wrh6SENz'); print('team', s, b.get('slug') if isinstance(b, dict) else b[:100])
