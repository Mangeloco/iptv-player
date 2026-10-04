"""Confirm what GitHub actually has: visibility, default branch, head sha, file count."""
import sys, os
sys.path.insert(0, os.path.dirname(__file__))
from api import call
s, r = call('gh', 'GET', '/repos/Mangeloco/iptv-player')
print('repo', s, 'private=' + str(r.get('private')), 'default=' + str(r.get('default_branch')), r.get('html_url'))
s, b = call('gh', 'GET', '/repos/Mangeloco/iptv-player/branches/main')
print('main head', s, (b.get('commit') or {}).get('sha', '')[:7])
s, t = call('gh', 'GET', '/repos/Mangeloco/iptv-player/git/trees/main?recursive=1')
files = [x['path'] for x in t.get('tree', []) if x['type'] == 'blob']
print('files', s, len(files))
print('\n'.join('  ' + f for f in files))
