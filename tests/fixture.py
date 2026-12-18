"""Only run on the isolated Docker fixture. All media and credentials are synthetic."""
import json, sys, time
from urllib.request import Request, urlopen
from urllib.error import HTTPError

url = 'http://jf-nc-test:8096'
headers = {'Authorization':'MediaBrowser Client="test", Device="test", DeviceId="demo", Version="1.0"',
           'Content-Type':'application/json'}
def req(path,body=None,expected=None):
    try:
        with urlopen(Request(url+path,headers=headers,data=json.dumps(body).encode() if body is not None else None),timeout=45) as response:
            data=response.read()
            if expected: raise AssertionError('Expected rejection on '+path)
            return json.loads(data) if data else None
    except HTTPError as error:
        if expected and error.code in expected: return
        print(error.code,path.split('?')[0],error.read()[:180])
        raise

for _ in range(30):
    try:
        info=req('/System/Info/Public')
        if isinstance(info,dict) and isinstance(info.get("StartupWizardCompleted"),bool):
            break
    except (OSError,ValueError):
        pass
    time.sleep(1)
else:
    raise TimeoutError("Jellyfin startup timed out")
if not info["StartupWizardCompleted"]:
    req('/Startup/Configuration',dict(UICulture="fr",MetadataCountryCode="FR",PreferredMetadataLanguage="fr"))
    req('/Startup/User')
    req('/Startup/User',dict(Name='Demo',Password='local-fixture-123'))
    req('/Startup/Complete',{})
req('/NextcloudBackup',expected=(401,403))
auth=req('/Users/AuthenticateByName',dict(Username='Demo',Pw='local-fixture-123'))
headers['Authorization']+=', Token="'+auth['AccessToken']+'"'
route='/NextcloudBackup'
assert 'Connected' in req(route)
def task():
    return next(t for t in req('/ScheduledTasks') if t['Key']=='NextcloudBackupWeekly')
t=task()
print(t['Triggers'])
assert t['Triggers'][0]['Type']=='WeeklyTrigger'
target=dict(Server='https://cloudtest',Account='demo',Folder='/test',FolderId=42)
req(route+'/Connect',dict(target,Server='http://cloudtest'),(400,))
req(route+'/Connect',dict(target,FolderId=43))
req(route+'/Poll',{},(400,))
req(route+'/Connect',target)
assert not req(route+'/Poll',{})['Waiting']
assert 'synthetic-access' not in str(req(route))
req('/ScheduledTasks/Running/'+t['Id'],{})
for _ in range(90):
    time.sleep(1)
    result=task()
    if result['State']=='Idle' and result.get('LastExecutionResult'):break
assert result['LastExecutionResult']['Status']=='Completed',result['LastExecutionResult']['Status']
assert req(route)['Verified']
assert req(route+'/Latest',{})['Verified']
import ssl
def inventory():
    with urlopen('https://cloudtest/check',context=ssl.create_default_context(cafile='/cert.crt')) as r:
        return json.load(r)['remaining']
assert len(inventory())==7
assert not req(route)['KeepThree']
assert req(route+'/Retention',True)['KeepThree']
assert req(route)['KeepThree']
assert len(inventory())==7
assert req(route+'/Latest',{})['Verified']
names=inventory()
assert len(names)==5 and 'unrelated.zip' in names and 'jellyfin-backup-20220101000000.zip' in names
assert all(f'jellyfin-backup-2020010{i}000000.zip' in names for i in [3,4])
assert len(req('/Backup'))==1
assert not req(route+'/Retention',False)['KeepThree']
req(route+'/Disconnect',{})
assert not req(route)['Connected']
print('Weekly backup, WebDAV, verification and disconnect OK')

# Disconnect must not change retention or delete any remote or local backup.
for _ in range(3):
    status = req(route)
    assert not status['Connected']
    assert not status['KeepThree']
    assert sorted(inventory()) == sorted(names)
    assert len(req('/Backup')) == 1
print('Disconnected state and backup inventory stable')
