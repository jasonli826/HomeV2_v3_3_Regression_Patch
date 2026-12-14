"""Browser UI smoke test using in-memory assets and explicitly mocked HTTP. No live backend."""
import json
import shutil
from pathlib import Path
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1] / 'src/HomeV2.Search.Host/Web'
ID = '00000000-0000-0000-0000-000000000001'
FIELDS = {k: [] for k in ['title','home_title','display','orderno','subject','grade','curriculum','series','type','keywords']}
FIELDS.update(title=['<img src=x onerror=alert(1)> Mathematics'], grade=['Grade 7'], subject=['Mathematics'], type=['Textbook'])

# Test harness only. It is never included in the production Web folder.
MOCK = '''
window.testState = { failure:false, engineError:false, catalogFailure:false, invalid:false, missingEngine:false, duplicateHit:false, wrongFilter:false, delay:0, requests:[] };
window.fetch = async (path, options) => {
 const state = window.testState;
 const response = (data, ok=true) => ({ok, status:ok?200:503, json:async()=>data});
 if (path==='/api/catalog') return state.catalogFailure ? response({Error:'Test-only unavailable'},false) : response({Mode:'Actual SQL + Azure',CorpusCount:1,Filters:{grade:['Grade 7'],subject:['Mathematics'],curriculum:[],series:[],type:['Textbook']}});
 if (path==='/api/compare') {
  const request=JSON.parse(options.body); state.requests.push(request);
  if(state.delay) await new Promise(resolve=>setTimeout(resolve,state.delay));
  if(state.failure) return response({Error:'Test-only scope changed'},false);
  const outcomes=['A','B','C'].map(Engine=>({Engine,Strategy:'Test double, not live',Milliseconds:1.2,Hits:[{Id:TEST_ID,Score:2}],Error:null}));
  if(state.missingEngine) outcomes.pop();
  if(state.duplicateHit) outcomes[0].Hits.push({Id:TEST_ID,Score:1});
  if(state.wrongFilter) request.Filters={grade:"Wrong grade"};
  if(state.invalid) outcomes.forEach(o=>Object.assign(o,{Hits:[],Milliseconds:null,Strategy:'Test-only rejected'}));
  if(state.engineError) Object.assign(outcomes[2],{Error:'Test-only engine error',Hits:null,Milliseconds:null});
  return response({Resources:[{Id:TEST_ID,Fields:TEST_FIELDS}],Result:{Request:request,Plan:{Tokens:['maths'],Filters:request.Filters,Invalid:state.invalid,Note:state.invalid?'Test-only invalid input':'Test-only interpretation'},Outcomes:outcomes,TotalMilliseconds:10.2,ScopeCheckMilliseconds:6.1}});
 }
 return response({Error:'Unexpected test path'},false);
};
'''

def load(page, catalog_failure=False):
    """Loads exact UI assets in memory; does not navigate to a restricted local URL."""
    html=(ROOT/'index.html').read_text()
    html=html.replace('<link rel="stylesheet" href="/styles.css">','<style>'+(ROOT/'styles.css').read_text()+'</style>')
    html=html.replace('<script defer src="/app.js"></script>','')
    harness='const TEST_ID='+json.dumps(ID)+';const TEST_FIELDS='+json.dumps(FIELDS)+';'+MOCK+'window.testState.catalogFailure='+str(catalog_failure).lower()+';'
    html=html.replace('</body>','<script>'+harness+'</script><script>'+(ROOT/'app.js').read_text()+'</script></body>')
    page.set_content(html)

def run():
    """Exercises result rendering, filters, downloads, errors, stale-result clearing and mobile layout."""
    with sync_playwright() as p:
        browser=p.chromium.launch(headless=True, executable_path=shutil.which('chromium'),args=['--no-sandbox'])
        page=browser.new_page(accept_downloads=True,viewport={'width':1366,'height':1000})
        errors=[]
        page.on('pageerror',lambda e:errors.append(str(e)))
        load(page)
        page.get_by_text('Verified live scope.',exact=False).wait_for(timeout=5000)
        page.locator('#keyword').fill('maths 7')
        page.locator('#filter-grade').select_option('Grade 7')
        page.locator('#searchBtn').click()
        page.get_by_text('Comparison complete.',exact=False).wait_for()
        assert page.locator('.hit').count()==3
        assert page.evaluate('testState.requests.at(-1).Filters')=={'grade':'Grade 7'}
        assert page.locator('.hit img').count()==0
        assert '<img src=x' in page.locator('.hit-title').first.inner_text()
        for btn in ('exportBtn','csvBtn'):
            with page.expect_download(timeout=5000) as d: page.locator('#'+btn).click()
            assert d.value.failure() is None
            content=Path(d.value.path()).read_text()
            assert ('Outcomes' if btn=='exportBtn' else 'Latency ms') in content
            if btn=='csvBtn': assert 'Filters' in content and 'Grade 7' in content, 'CSV omits active filters'
        page.locator('#keyword').fill('science 6')
        assert page.locator('.hit').count()==0 and page.locator('#exportBtn').is_disabled()
        page.evaluate('testState.delay=500')
        page.locator('#searchBtn').click()
        assert page.locator('#keyword').is_disabled() and page.locator('#filter-grade').is_disabled()
        assert page.locator('[data-query="maths grade 7"]').is_disabled()
        page.get_by_text('Comparison complete.',exact=False).wait_for()
        assert page.locator('#keyword').is_enabled() and page.locator('#filter-grade').is_enabled()
        page.locator('#filter-grade').select_option('')
        assert page.locator('.hit').count()==0 and page.locator('#csvBtn').is_disabled()
        page.evaluate('testState.delay=0;testState.invalid=true')
        page.locator('#searchBtn').click()
        page.get_by_text('Search rejected:',exact=False).wait_for()
        assert page.locator('#exportBtn').is_disabled() and page.locator('#csvBtn').is_disabled()
        page.evaluate('testState.invalid=false;testState.engineError=true')
        page.locator('#searchBtn').click()
        page.get_by_text('1 engine(s) failed.',exact=False).wait_for()
        assert page.locator('.hit').count()==2
        assert page.locator('#exportBtn').is_disabled() and page.locator('#csvBtn').is_disabled(), 'Incomplete comparison remains exportable'
        page.evaluate('testState.engineError=false;testState.missingEngine=true')
        page.locator('#searchBtn').click()
        page.get_by_text('Incomplete comparison response',exact=False).wait_for(timeout=3000)
        assert page.locator('.hit').count()==0 and page.locator('#exportBtn').is_disabled()
        page.evaluate('testState.missingEngine=false;testState.duplicateHit=true')
        page.locator('#searchBtn').click()
        page.get_by_text('Incomplete or duplicate engine hits.',exact=False).wait_for(timeout=3000)
        assert page.locator('#csvBtn').is_disabled()
        page.evaluate('testState.duplicateHit=false;testState.wrongFilter=true')
        page.locator('#searchBtn').click()
        page.get_by_text('Comparison response does not match the requested filters.',exact=False).wait_for(timeout=3000)
        assert page.locator('#exportBtn').is_disabled()
        page.evaluate('testState.wrongFilter=false')
        page.evaluate('testState.failure=true')
        page.locator('#searchBtn').click()
        page.get_by_text('Test-only scope changed').wait_for()
        assert page.locator('.hit').count()==0 and page.locator('#exportBtn').is_disabled()
        page.evaluate('testState.failure=false;testState.engineError=false')
        page.set_viewport_size({'width':390,'height':844})
        for query in ['maths grade 7','7 maths','sec maths tb 7','science 6','scince 6','sceince 6','maths 4e']:
            before=page.evaluate('testState.requests.length')
            page.locator('[data-query="'+query+'"]').click()
            assert page.locator('#keyword').input_value()==query
            assert page.evaluate('testState.requests.length')==before
            page.locator('#searchBtn').click()
            page.get_by_text('Comparison complete.',exact=False).wait_for()
            assert page.evaluate('testState.requests.length')==before+1
            assert page.evaluate('testState.requests.at(-1).Keyword')==query
        page.locator('[data-query="scince 6"]').click()
        page.locator('#searchBtn').click()
        page.get_by_text('Comparison complete.',exact=False).wait_for()
        assert page.evaluate('testState.requests.at(-1).Keyword')=='scince 6'
        assert page.evaluate('document.documentElement.scrollWidth <= innerWidth')
        other=browser.new_page()
        load(other,True)
        other.get_by_text('Live connection unavailable:',exact=False).wait_for()
        assert other.locator('#searchBtn').is_disabled()
        assert not errors,errors
        browser.close()
        print('PASS: browser smoke — three panels, filters, safe text rendering, JSON/CSV downloads, engine errors, stale-result clearing, mobile layout, unavailable catalog, criteria-change invalidation, in-flight input locking, rejected-query export protection, filter-complete CSV, missing-engine and duplicate-hit rejection, response-filter validation, incomplete comparison export protection. Mocked HTTP only.')

if __name__=='__main__': run()
