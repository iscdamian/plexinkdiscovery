import React,{useEffect,useState} from 'react'
import {createRoot} from 'react-dom/client'
import {Activity,ArrowDownToLine,ArrowRight,ArrowUpRight,BookOpen,Building2,Check,ChevronLeft,ChevronRight,CircleDollarSign,Compass,Database,Disc3,Download,ExternalLink,FileDown,Globe2,Grid2X2,Inbox,Layers3,MapPin,Menu,Play,Radio,RefreshCw,ScanLine,Search,Settings2,ShieldCheck,SlidersHorizontal,Users,X} from 'lucide-react'
import type {LucideIcon} from 'lucide-react'
import regions from './map.json'
import './style.css'

type Row=Record<string,any>
const pages:Record<string,LucideIcon>={'Overview':Grid2X2,'Artists':Users,'Studios':Building2,'Discovery':ScanLine,'Coverage':Globe2,'Budget':CircleDollarSign,'Exports':FileDown,'Outreach':Inbox}
const descriptions:Record<string,string>={Overview:'Artist discovery across the United States and Mexico.',Artists:'Professional identities, contact channels and source evidence.',Studios:'Studio websites, profiles and artist affiliations.',Discovery:'Schedule locality searches and manage the job queue.',Coverage:'Explore search activity across imported localities.',Budget:'Monitor provider usage and manage spending limits.',Exports:'Generate and download permissioned CSV datasets.',Outreach:'Track contact history, follow-ups and permanent opt-outs.'}
const number=(n:unknown)=>n==null?'—':Number(n).toLocaleString()
const usd=(n:unknown)=>n==null?'—':Number(n).toLocaleString('en-US',{style:'currency',currency:'USD',maximumFractionDigits:3})
const label=(k:string)=>k.replaceAll('_',' ').replace(/([a-z])([A-Z])/g,'$1 $2')
async function api(path:string,method='GET',body?:unknown){
 const raw=typeof body==='string'
 const res=await fetch('/api/'+path,{method,headers:{'X-PlexInk':'admin','Content-Type':raw?'text/plain':'application/json'},body:body===undefined?undefined:raw?body:JSON.stringify(body)})
 if(!res.ok){const problem=await res.json().catch(()=>({}));throw Error(problem.detail||problem.title||'Request failed ('+res.status+')')}
 return res.status===204?null:res.json()
}
function useData(path:string,rev:number){
 const [v,set]=useState<{data:any,error?:string}>({data:null})
 useEffect(()=>{let live=true;set({data:null});api(path).then(data=>live&&set({data})).catch(e=>live&&set({data:null,error:e.message}));return()=>{live=false}},[path,rev])
 return v
}
function Status({v}:{v:string}){return <span className={'status '+( /Dead|Error|Failed|Rejected|DoNotContact/.test(v)?'red':/Verified|Completed|Searched|Ready/.test(v)?'green':'')}><i/>{label(v)}</span>}
function Table({rows,cols,action,empty='No records yet.'}:{rows:Row[]|null,cols:string[],action?:(r:Row)=>React.ReactNode,empty?:string}){
 return <div className="scroll"><table><thead><tr>{cols.map(c=><th key={c}>{label(c)}</th>)}{action&&<th aria-label="Actions"/>}</tr></thead><tbody>{rows?.map((r,i)=><tr key={r.id??r.artist_id??i}>{cols.map(c=><td key={c}>{cell(c,r[c])}</td>)}{action&&<td>{action(r)}</td>}</tr>)}</tbody></table>{!rows?.length&&<div className="empty"><Database size={22}/>{rows?empty:'Loading records…'}</div>}</div>
}
function cell(key:string,val:any):React.ReactNode{
 if(val==null||val==='')return <span className="muted">—</span>
 if(key.includes('status'))return <Status v={String(val)}/>
 if(key==='instagram_username')return <a target="_blank" rel="noreferrer" href={'https://www.instagram.com/'+encodeURIComponent(val)+'/'}>@{val}</a>
 if(typeof val==='string'&&/^https?:\/\//.test(val))return <a href={val} target="_blank" rel="noreferrer">{new URL(val).host} <ExternalLink size={11}/></a>
 if(Array.isArray(val))return val.length
 if(typeof val==='boolean')return val?'Yes':'No'
 if(typeof val==='string'&&/^\d{4}-\d\d-\d\dT/.test(val))return new Date(val).toLocaleDateString()
 return String(val)
}
function MapPanel({rev,full=false}:{rev:number,full?:boolean}){
 const [mode,sm]=useState('Coverage'),[country,sc]=useState('')
 const {data,error}=useData('geography/map?country='+country,rev)
 return <section className="panel atlas"><div className="panelhead"><div><span className="kicker"><Globe2 size={13}/> Geographic intelligence</span><h2>{full?'Locality map':'Discovery footprint'}</h2></div><select aria-label="Map country" value={country} onChange={e=>sc(e.target.value)}><option value="">US + MX</option><option>US</option><option>MX</option></select></div>
 <div className="map"><svg viewBox="0 0 680 478" aria-label="United States and Mexico geographic coverage map"><defs><pattern id="dots" width="12" height="12" patternUnits="userSpaceOnUse"><circle cx="2" cy="2" r=".85" fill="#a6beb0"/></pattern></defs><rect width="680" height="478" fill="url(#dots)"/>{regions.map((r,i)=><path key={i} d={r.d} fill={['USA','MEX'].includes(r.country)?'#d4e3cd':'#e0e7dc'} stroke="#a0b69b" strokeWidth="1.1"/>)}{(data??[]).filter((r:Row)=>+r.lon>=-132&&+r.lon<=-64&&+r.lat<=53&&+r.lat>=12).map((r:Row,i:number)=><circle key={i} cx={(+r.lon+132)*10} cy={(53-r.lat)*12} r={mode==='Density'?Math.min(8,1+Math.sqrt(+r.artists)):r.searched?3.4:1.4} fill={mode==='Density'?r.artists?'#b34b39':'#849d87':r.searched?'#276549':'#91a98a'}><title>{r.localities} localities · {r.searched} searched · {r.artists} artists</title></circle>)}
 <text x="370" y="159">UNITED STATES</text><text x="300" y="365">MEXICO</text><text className="ocean" x="83" y="294">Pacific Ocean</text><text className="ocean" x="504" y="326">Gulf of Mexico</text></svg>
 <div className="segment">{['Coverage','Density'].map(m=><button key={m} className={mode===m?'on':''} onClick={()=>sm(m)}>{m}</button>)}</div><Compass className="compass" size={21}/></div>
 <div className="legend"><span><i/>{mode==='Coverage'?'Searched locality':'Artist work location'}</span><span><i/>Imported locality</span>{error&&<em>{error}</em>}</div></section>
}
type Action=(fn:()=>Promise<any>,msg:string)=>Promise<void>
function Overview({rev,go}:{rev:number,go:(p:string)=>void}){
 const {data:s,error}=useData('statistics',rev),{data:jobs}=useData('discovery/jobs?pageSize=5',rev),{data:cost}=useData('budget',rev)
 const metrics:[string,unknown,LucideIcon,string][]=[['Total artists',s?.total_artists,Users,'Unique professional identities'],['Verified artists',s?.verified_artists,ShieldCheck,'Reviewed professional identities'],['Imported localities',s?.localities,MapPin,'United States and Mexico'],['Total spending',s?usd(s.spending):null,CircleDollarSign,'Reserved provider costs']]
 return <>{error&&<p role="alert">{error}</p>}<div className="metrics">{metrics.map(([k,v,I,sub])=><section className="metric" key={k}><div><span>{k}</span><I size={17}/></div><strong>{typeof v==='string'?v:number(v)}</strong><small>{sub}</small></section>)}</div>
 <div className="overviewgrid"><MapPanel rev={rev}/><section className="panel signals"><span className="kicker"><Activity size={14}/> Pipeline</span><h2>Discovery activity</h2><div className="bigstat"><strong>{number(s?.searched)}</strong><span>localities searched</span></div><div className="track"><i style={{width:(s?.localities?100*s.searched/s.localities:0)+'%'}}/></div><small>{number(s?.localities)} imported localities</small>
 <dl>{[['Running jobs',s?.active_jobs],['Failed jobs',s?.failed_jobs],['Artists added today',s?.today],['Artists this week',s?.this_week]].map(([k,v])=><div key={k}><dt>{k}</dt><dd>{number(v)}</dd></div>)}</dl><button className="textbutton" onClick={()=>go('Discovery')}>Manage discovery <ArrowRight size={15}/></button></section></div>
 <section className="panel"><div className="panelhead"><h2>Recent discovery jobs</h2><button className="textbutton" onClick={()=>go('Discovery')}>View all <ArrowUpRight size={14}/></button></div><Table rows={jobs} cols={['city_name','country_code','provider','status','step']} empty="Scheduled locality searches will appear here."/></section>
 <div className="strip">{[['US artists',s?.us],['Mexico artists',s?.mx],['Instagram profiles',s?.instagram_profiles],['Business emails',s?.business_emails],['Business phones',s?.business_phones],['Studios',s?.studios],['Merged duplicates',s?.merged],['Cost per artist',usd(s?.cost_per_artist)],['Daily budget',usd(cost?.daily)]].map(([k,v])=><div key={k}><small>{k}</small><strong>{v??'—'}</strong></div>)}</div></>
}
function Form({fields,onSubmit,button,initial={}}:{fields:string[],onSubmit:(data:Record<string,string>)=>void,button:string,initial?:Row}){
 return <form className="fields" onSubmit={e=>{e.preventDefault();onSubmit(Object.fromEntries(new FormData(e.currentTarget)) as Record<string,string>)}}>{fields.map(k=><label key={k}>{label(k)}<input name={k} defaultValue={initial[k]??''}/></label>)}<button className="primary">{button}</button></form>
}
function App(){
 const current=()=>{const p=decodeURIComponent(location.hash.slice(1));return p in pages?p:'Overview'}
 const [page,sp]=useState(current),[rev,sr]=useState(0),[nav,sn]=useState(false),[notice,setNotice]=useState(''),[selected,ss]=useState<Row|null>(null)
 const go=(p:string)=>{location.hash=p;sp(p);sn(false);ss(null);setNotice('')}
 useEffect(()=>{const h=()=>{sp(current());ss(null)};window.addEventListener('hashchange',h);return()=>window.removeEventListener('hashchange',h)},[])
 const action:Action=async(fn,msg)=>{try{const result=await fn();setNotice(msg||JSON.stringify(result));sr(x=>x+1)}catch(e){setNotice((e as Error).message)}}
 const P=pages[page]
 return <div className="shell">{nav&&<button className="backdrop" aria-label="Close navigation" onClick={()=>sn(false)}/>}<aside className={nav?'open':''}><div className="brand"><span><Disc3 size={25}/></span>PlexInk<span className="branddot">.</span></div><div className="workspace"><div className="avatar"><Layers3 size={17}/></div><div><b>Discovery engine</b><small>Admin workspace</small></div></div>
 <div className="navgroup">Workspace</div>{Object.entries(pages).map(([k,I],i)=><React.Fragment key={k}>{i===5&&<div className="navgroup second">Operations</div>}<button className={'navitem '+(page===k?'active':'')} onClick={()=>go(k)}><I size={17}/>{k}{page===k&&<i/>}</button></React.Fragment>)}<div className="operator"><ShieldCheck size={16}/><div>Administrator<small>Private console</small></div></div></aside>
 <main><header><div><button className="menub" onClick={()=>sn(true)} aria-label="Open navigation"><Menu/></button><span>Workspace</span><ChevronRight size={13}/><b>{page}</b></div><button className="refresh" onClick={()=>sr(x=>x+1)}><RefreshCw size={14}/> Refresh</button></header>
 <article><div className="title"><div><span className="kicker"><P size={14}/>{page==='Overview'?'Discovery console':'Workspace'}</span><h1>{page==='Overview'?'Discovery overview':page==='Artists'?'Artist directory':page==='Budget'?'Budget management':page==='Coverage'?'Geographic coverage':page}</h1><p>{descriptions[page]}</p></div>{page==='Overview'&&<button className="primary" onClick={()=>go('Discovery')}><Play size={14}/> Start discovery</button>}</div>
 {notice&&<div role="status" className="notice">{notice}<button aria-label="Dismiss" onClick={()=>setNotice('')}><X size={16}/></button></div>}
 {page==='Overview'?<Overview rev={rev} go={go}/>:<Workspace key={page} page={page} rev={rev} action={action} inspect={ss}/>}</article></main>
 {selected&&<Detail row={selected} rev={rev} action={action} close={()=>ss(null)}/>}</div>
}
function Workspace({page,rev,action,inspect}:{page:string,rev:number,action:Action,inspect:(r:Row)=>void}){
 const [tab,st]=useState(''),[pg,pgSet]=useState(1),[filter,sf]=useState<Record<string,string>>({}),[estimate,se]=useState<Row|null>(null)
 const [kind,sk]=useState('tattoo_artists_all'),[inc,si]=useState(false),[advanced,sa]=useState(false)
 const {data:kinds}=useData('exports/kinds',rev)
 const [review,sReview]=useState<Row|null>(null),[studio,sStudio]=useState<Row|null>(null)
 const {data:reviewData}=useData(review?'review/'+review.id:'session',rev)
 const {data:metrics}=useData('metrics',rev)
 const {data:terms}=useData('discovery/terms',rev)
 const {data:budget}=useData('budget',rev)
 const views:Record<string,string[]>={Artists:['Directory','Duplicates','Review'],Discovery:['Jobs','Query log','Providers'],Coverage:['Localities','Summary'],Outreach:['Pipeline','Suppression'],Budget:['Usage'],Exports:['History'],Studios:['Directory']}
 const view=tab||views[page][0]
 const endpoints:Record<string,string>={Artists:view==='Duplicates'?'duplicates':view==='Review'?'review':'artists',Studios:'studios',Discovery:view==='Query log'?'discovery/queries':view==='Providers'?'providers':'discovery/jobs',Coverage:view==='Summary'?'geography/coverage':'geography/cities',Budget:'providers/usage',Exports:'exports',Outreach:view==='Suppression'?'suppression':'outreach'}
 const query=new URLSearchParams({...Object.fromEntries(Object.entries(filter).filter(([,v])=>v!=='')),page:String(pg),pageSize:'25'})
 const {data,error}=useData(endpoints[page]+'?'+query,rev)
 const cols:Record<string,string[]>={artists:['artist_name','instagram_username','city','business_email','lead_score','verification_status'],duplicates:['left_name','right_name','reason','status'],review:['entity_type','url','provider'],studios:['name','website_url','instagram_username','artists','discovery_status'],
 'discovery/jobs':['city_name','state_code','provider','step','status','last_error'],'discovery/queries':['city_name','provider','query_text','new_artists','duplicates'],providers:['name','enabled','unit_usd','monthly_limit','consecutive_failures'],
 'geography/cities':['city_name','state_code','country_code','population','discovery_status','total_queries_executed'],'geography/coverage':['state_name','discovery_status','localities','searched','queries','artists'],'providers/usage':['provider','day','requests','cost'],exports:['kind','status','rows','created_at','error'],outreach:['artist_name','status','next_follow_up','lead_score'],suppression:['identity_key','reason','created_at']}
 const change=(k:string,v:string)=>{sf({...filter,[k]:v});pgSet(1)}
 const params=(f:Row)=>Object.fromEntries(Object.entries(f).filter(([,v])=>v!==''&&v!=null))
 const upload=(path:string)=><label className="upload"><BookOpen size={14}/> Import CSV<input type="file" accept=".csv" onChange={e=>{const f=e.target.files?.[0];if(f)action(async()=>api(path,'POST',await f.text()),'CSV imported.')}}/></label>
 return <>{page==='Coverage'&&<MapPanel rev={rev} full/>}
 {page==='Discovery'&&<section className="panel block"><h2>Campaign scope</h2><Form fields={['country','state','city']} initial={{country:'US,MX'}} button="Estimate campaign" onSubmit={async f=>{try{se({scope:params(f),result:await api('discovery/estimate','POST',params(f))})}catch(e){await action(()=>Promise.reject(e),'')}}}/>
 {estimate&&<div className="estimate"><span>{number(estimate.result.localities)} localities · {estimate.result.providers.map((r:Row)=>r.provider+' '+(r.minimumInitialRequests<r.initialRequests?r.minimumInitialRequests+'–':'')+r.initialRequests+' requests ('+(r.minimumInitialRequests<r.initialRequests?usd(r.estimatedMinimumInitialUsd)+'–':'')+usd(r.estimatedInitialUsd)+')').join(', ')}</span><button className="primary" onClick={()=>action(()=>api('discovery/start','POST',estimate.scope),'Campaign queued.')}>Queue campaign</button></div>}
 <div className="buttons">{['pause','resume'].map(x=><button key={x} onClick={()=>action(()=>api('discovery/'+x,'POST'),'Discovery '+(x==='pause'?'paused.':'resumed.'))}>{x==='pause'?'Pause discovery':'Resume discovery'}</button>)}</div></section>}
 {page==='Discovery'&&view==='Providers'&&<section className="panel block"><h2>Search terminology</h2><p>Enter terms separated by a vertical bar. The worker alternates languages as a locality expands.</p><Form key={rev} fields={['English','Spanish']} initial={{English:terms?.english?.join('|'),Spanish:terms?.spanish?.join('|')}} button="Save terms" onSubmit={f=>action(()=>api('discovery/terms','PUT',{english:f.English.split('|').map(x=>x.trim()),spanish:f.Spanish.split('|').map(x=>x.trim())}),'Search terminology saved.')}/></section>}
 {page==='Budget'&&<div className="strip" style={{marginBottom:16}}>{[['Per candidate',metrics?.cost_per_candidate],['Per verified artist',metrics?.cost_per_verified],['Per usable contact',metrics?.cost_per_contact]].map(([k,v])=><div key={k}><small>{k}</small><strong>{usd(v)}</strong></div>)}</div>}
 {page==='Budget'&&<section className="panel block"><h2>Spending limits</h2><p>Today {usd(budget?.daily_used)} · This month {usd(budget?.monthly_used)}</p>{budget&&<Form key={rev} fields={['daily','monthly']} initial={budget} button="Save limits" onSubmit={f=>action(()=>api('budget','PUT',{daily:Number(f.daily),monthly:Number(f.monthly)}),'Spending limits saved.')}/>}</section>}
 {page==='Exports'&&<section className="panel block"><h2>New CSV export</h2><div className="fields"><label>Dataset<select value={kind} onChange={e=>sk(e.target.value)}>{(kinds??[kind]).map((k:string)=><option key={k}>{k}</option>)}</select></label>{kind.startsWith('tattoo_artists')&&<label className="check"><input type="checkbox" checked={inc} onChange={e=>si(e.target.checked)}/> Since last export</label>}</div>
 <Form fields={kind.startsWith('tattoo_artists')?['country','state','city','minLeadScore','contactMethod','verificationStatus','tattooStyle','since','outreachStatus']:[]} button="Generate CSV" onSubmit={f=>action(()=>api('exports','POST',{kind,incremental:kind.startsWith('tattoo_artists')&&inc,filters:Object.values(f).some(Boolean)?{...params(f),minLeadScore:f.minLeadScore?Number(f.minLeadScore):undefined}:null}),'Export queued. Refresh to check completion.')}/></section>}
 <section className="panel"><div className="panelhead"><div className="tabs">{views[page].map(t=><button key={t} className={view===t?'chosen':''} onClick={()=>{st(t);pgSet(1);sf({})}}>{t}</button>)}</div>{page==='Outreach'?upload('outreach/import'):page==='Artists'&&view==='Directory'?upload('imports/csv'):null}</div>
 {(['Artists','Coverage'].includes(page)&&['Directory','Localities'].includes(view))&&<div className="filters"><label className="search"><Search size={15}/><input placeholder={page==='Artists'?'Search artists or handles':'Search localities'} value={filter[page==='Artists'?'search':'city']??''} onChange={e=>change(page==='Artists'?'search':'city',e.target.value)}/></label><select aria-label="Country" value={filter.country??''} onChange={e=>change('country',e.target.value)}><option value="">All countries</option><option>US</option><option>MX</option></select><button onClick={()=>sa(!advanced)}><SlidersHorizontal size={14}/> Filters</button></div>}
 {advanced&&<div className="block"><Form fields={page==='Artists'?['state','city','minLeadScore','bookingMethod','contactMethod','tattooStyle','verificationStatus','minConfidence','independent','sort']:['state','municipality','minPopulation','maxPopulation','status','provider','since']} initial={filter} button="Apply filters" onSubmit={f=>{sf({...filter,...f});pgSet(1)}}/></div>}
 {error&&<p className="block" role="alert">{error}</p>}
 <Table rows={view==='Providers'?data?.accounts:data} cols={cols[endpoints[page]]} action={['Artists','Studios','Exports','Discovery','Outreach','Coverage'].includes(page)?r=>{
 if(page==='Studios')return <button onClick={()=>sStudio(r)}>Details</button>
 if(view==='Providers'&&['Brave','SerpApi','Wikidata','Meta'].includes(r.name))return <button onClick={()=>action(()=>api('providers/'+r.name,'PUT',{enabled:!r.enabled}),'Provider preference saved. Credentials are configured on the server.')}>{r.enabled?'Pause':'Enable'}</button>
 if(view==='Review')return <button onClick={()=>sReview(r)}>Classify</button>
 if(view==='Localities'&&r.last_discovery_date)return <button onClick={()=>action(()=>api('geography/cities/'+r.id+'/rediscovery','POST',{when:new Date().toISOString()}),'Rediscovery scheduled.')}>Rediscover</button>
 if(page==='Artists'&&view==='Directory'||page==='Outreach'&&view==='Pipeline')return <button onClick={()=>inspect(r)}>Review <ChevronRight size={12}/></button>
 if(view==='Duplicates')return <div className="buttons">{(r.status==='Pending'?['merge','reject']:r.status==='Merged'?['undo']:[]).map(x=><button key={x} onClick={()=>action(()=>api('duplicates/'+r.id+'/'+x,'POST'),'Duplicate review saved.')}>{x}</button>)}</div>
 if(page==='Exports'&&r.status==='Completed')return <a className="download" href={'/api/exports/'+r.id+'/download'}><Download size={14}/> CSV</a>
 if(view==='Jobs'&&['Dead','Queued','Processing','Waiting'].includes(r.status))return <button onClick={()=>action(()=>api(r.status==='Dead'?'discovery/jobs/'+r.id+'/retry':'discovery/cancel?id='+r.id,'POST'),'Job updated.')}>{r.status==='Dead'?'Retry':'Cancel'}</button>
 return null}:undefined}/>
 {!['Summary','Providers','Usage'].includes(view)&&<div className="pagination"><span>Page {pg}</span><button disabled={pg===1} onClick={()=>pgSet(pg-1)}><ChevronLeft size={14}/></button><button disabled={!Array.isArray(data)||data.length<25} onClick={()=>pgSet(pg+1)}><ChevronRight size={14}/></button></div>}</section>
 {review&&<div className="overlay"><div className="drawer" role="dialog"><div className="panelhead"><h2>Review candidate</h2><button onClick={()=>sReview(null)} aria-label="Close"><X size={16}/></button></div><div className="block"><a href={review.url} target="_blank" rel="noreferrer">Open source <ExternalLink size={12}/></a><Table rows={reviewData} cols={['field','value','model','classification']}/><Form fields={['entityType','name','instagram','cityId','evidence']} initial={{entityType:'IndividualTattooArtist'}} button="Save classification" onSubmit={f=>action(()=>api('review/'+review.id+'/classify','POST',{...params(f),cityId:f.cityId?Number(f.cityId):undefined}),'Review recorded.')}/></div></div></div>}
 {studio&&<div className="overlay"><div className="drawer" role="dialog"><div className="panelhead"><h2>{studio.name||'Studio details'}</h2><button onClick={()=>sStudio(null)} aria-label="Close"><X size={16}/></button></div><div className="block"><dl>{['website_url','instagram_username','city_name','state_name','country_code','discovery_status','source_url'].map(k=><div key={k}><dt>{label(k)}</dt><dd>{cell(k,studio[k])}</dd></div>)}</dl><h3>Associated artists</h3>{studio.artists?.length?studio.artists.map((id:string)=><button key={id} onClick={()=>{sStudio(null);inspect({artist_id:id})}}>Review {id.slice(0,8)}</button>):<p>No artists linked.</p>}</div></div></div>}</>
}
function Detail({row,rev,action,close}:{row:Row,rev:number,action:Action,close:()=>void}){
 const id=row.artist_id
 const {data:a}=useData('artists/'+id,rev),{data:e}=useData('artists/'+id+'/evidence',rev),{data:h}=useData('outreach/'+id+'/history',rev)
 const [status,s]=useState('NotContacted')
 return <div className="overlay"><div className="drawer" role="dialog" aria-label="Artist review"><div className="panelhead"><h2>{a?.artist_name||a?.instagram_username||'Artist review'}</h2><button onClick={close} aria-label="Close"><X size={17}/></button></div><div className="block"><dl>{['city','instagram_username','business_email','business_phone','website_url','lead_score','verification_status','outreach_status'].map(k=><div key={k}><dt>{label(k)}</dt><dd>{cell(k,a?.[k])}</dd></div>)}</dl>
 <h3>Verification & identity</h3><Form fields={['artistName','instagramUsername','cityId','verificationStatus','evidence']} button="Save review" onSubmit={f=>action(()=>api('artists/'+id,'PATCH',{...Object.fromEntries(Object.entries(f).filter(([,v])=>v)),cityId:f.cityId?Number(f.cityId):undefined}),'Review saved.')}/>
 <h3>Outreach update</h3><select value={status} onChange={e=>s(e.target.value)}>{'NotContacted ReadyForContact Contacted Responded Interested NotInterested FollowUpRequired Converted DoNotContact InvalidContact'.split(' ').map(x=><option key={x}>{x}</option>)}</select><Form fields={['notes','nextFollowUp','lastContactDate']} button="Update status" onSubmit={f=>action(()=>api('outreach/'+id,'PATCH',{status,...Object.fromEntries(Object.entries(f).filter(([,v])=>v))}),'Outreach updated.')}/>
 <h3>Field evidence</h3><Table rows={e} cols={['field','value','url']}/><h3>Contact history</h3><Table rows={h} cols={['status','notes','created_at']}/></div></div></div>
}
createRoot(document.getElementById('root')!).render(<App/>)
