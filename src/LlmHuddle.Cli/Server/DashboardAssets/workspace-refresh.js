'use strict';
let workspaceProjectItems=[],workspaceProjectsReady=false,workspaceProjectsWanted=30,workspaceProjectNext=null;
let workspaceProjectFlight=null,workspaceProjectEpoch=0,workspaceProjectLastAttempt=0,workspaceRefreshTimer=null,workspaceProjectListUpdater=null;
const workspaceProjectSubscribers=new Set();
const workspaceIsVisible=()=>document.visibilityState!=='hidden';

// Reuse keyed rows. In particular, never detach or move the currently focused row.
function workspaceReconcileRows(container,items,keyOf,make,update,emptyMessage) {
  const existing=new Map(Array.from(container.children).filter(child=>child._workspaceRowKey!=null).map(child=>[child._workspaceRowKey,child]));
  const active=document.activeElement,focused=Array.from(container.children).find(child=>child===active||child.contains?.(active));
  const ordered=items.map(item=>{const key=String(keyOf(item));let row=existing.get(key);if(!row){row=make(item);row._workspaceRowKey=key}update(row,item);return row});
  if(focused&&!ordered.includes(focused))ordered.push(focused);
  for(const child of Array.from(container.children))if(!ordered.includes(child))child.remove();
  ordered.forEach((row,index)=>{if(container.children[index]!==row&&row!==focused)container.insertBefore(row,container.children[index]||null)});
  if(!ordered.length&&!container.children.length&&emptyMessage)empty(container,emptyMessage);
}
const workspaceThreadLists=new Map(),workspaceExpandedProjects=new Set();
function workspaceThreadState(id){if(!workspaceThreadLists.has(id))workspaceThreadLists.set(id,{items:[],ready:false,flight:null});return workspaceThreadLists.get(id)}
function workspaceThreadHeading(thread) {
  const source = thread.title?.trim() || thread.summary?.trim() || thread.goal?.trim();
  if (!source) return 'Untitled thread';
  const line = source.split(/[\r\n]/, 1)[0].replace(/^#{1,6}\s+/, '').replace(/\s+/g, ' ');
  const firstSentence = line.split(/(?<=[.!?])\s/, 1)[0];
  const characters = Array.from(firstSentence);
  if (characters.length <= 52) return firstSentence;
  const subject = firstSentence.split(/\s+(?:that|which)\s+/i, 1)[0];
  if (subject.length >= 12 && subject.length <= 52) return subject;
  const prefix = characters.slice(0, 51).join('');
  return (prefix.replace(/\s+\S*$/, '') || prefix) + '…';
}
function workspaceUpdateThreadRows(id,mount){const state=workspaceThreadState(id);workspaceReconcileRows(mount,state.items,item=>(item.huddle||item).huddleId,()=>node('a',undefined,'nav-link project-thread'),(link,item)=>{const h=item.huddle||item;link.href=fragment('project',id,'huddle',h.huddleId);link.textContent=workspaceThreadHeading(h);link.title=link.textContent;const parts=location.hash.slice(1).split('/').map(decodeURIComponent);if(parts[0]==='project'&&parts[1]===id&&parts[2]==='huddle'&&parts[3]===h.huddleId)link.setAttribute('aria-current','page');else link.removeAttribute('aria-current')},state.ready?'No threads yet.':'Loading threads…')}
async function workspaceRefreshThreads(id){if(!signedIn||!workspaceIsVisible())return;const state=workspaceThreadState(id);if(state.flight)return state.flight;const epoch=workspaceProjectEpoch;state.flight=(async()=>{try{const result=await api('/projects/'+encodeURIComponent(id)+'/huddles');if(!signedIn||epoch!==workspaceProjectEpoch)return;state.items=result.items||[];state.ready=true;workspaceUpdateSidebar()}catch{/* Retain rows and retry next refresh. */}})().finally(()=>state.flight=null);return state.flight}
function workspaceUpdateSidebar(){
workspaceReconcileRows($('projects'),workspaceProjectItems,item=>item.projectId,
()=>{const row=node('div',undefined,'project-nav-row'),head=node('div',undefined,'project-nav-head'),toggle=node('button',undefined,'project-disclosure'),link=node('a',undefined,'nav-link'),panel=node('div',undefined,'project-thread-panel'),label=node('h3','Threads','project-thread-heading'),start=node('a','+ New thread','nav-link project-new-thread'),list=node('div'),settings=node('a','⚙','project-settings');toggle.type='button';link.append(node('strong'));append(head,toggle,link,settings);append(panel,label,start,list);append(row,head,panel);return row},
(row,project)=>{const head=row.children[0],toggle=head.children[0],link=head.children[1],panel=row.children[1],start=panel.children[1],list=panel.children[2],id=project.projectId,expanded=workspaceExpandedProjects.has(id);row.dataset.projectId=id;link.href=projectHome(id);link.children[0].textContent=project.name;link.title='Open '+project.name;const settings=head.children[2];settings.hidden=!studioEnabled;settings.href=fragment('project',id);settings.title='Settings of '+project.name;settings.setAttribute('aria-label',settings.title);panel.id='project-threads-'+id;panel.hidden=!expanded;toggle.textContent=expanded?'▾':'▸';toggle.setAttribute('aria-label',(expanded?'Collapse':'Expand')+' threads for '+project.name);toggle.setAttribute('aria-expanded',String(expanded));toggle.setAttribute('aria-controls',panel.id);toggle.onclick=async()=>{if(workspaceExpandedProjects.has(id))workspaceExpandedProjects.delete(id);else workspaceExpandedProjects.add(id);workspaceUpdateSidebar();if(workspaceExpandedProjects.has(id))await workspaceRefreshThreads(id)};start.href=fragment('project',id,'start-huddle');start.setAttribute('aria-label','New thread in '+project.name);const parts=location.hash.slice(1).split('/').map(decodeURIComponent);if(parts[0]==='project'&&parts[1]===id&&!parts[2])link.setAttribute('aria-current','page');else link.removeAttribute('aria-current');if(parts[0]==='project'&&parts[1]===id&&parts[2]==='start-huddle')start.setAttribute('aria-current','page');else start.removeAttribute('aria-current');if(expanded)workspaceUpdateThreadRows(id,list)},'No projects yet. Projects created by your connected agents appear here.');
projectOffset=workspaceProjectNext;$('more-projects').hidden=workspaceProjectNext===null;$('nav-start-huddle').hidden=true;for(const listener of workspaceProjectSubscribers)if(listener(workspaceOverviewProjects())===false)workspaceProjectSubscribers.delete(listener)
}
async function workspaceRefreshVisibleThreads(){const ids=new Set(workspaceExpandedProjects),parts=location.hash.slice(1).split('/').map(decodeURIComponent);if(parts[0]==='project'&&parts[1])ids.add(parts[1]);await Promise.all(Array.from(ids,workspaceRefreshThreads))}
function workspaceOverviewProjects(){return {items:workspaceProjectItems.slice(0,8),nextOffset:workspaceProjectItems.length>8||workspaceProjectNext!==null?8:null}}
function workspaceSubscribeProjects(listener){workspaceProjectSubscribers.add(listener);return()=>workspaceProjectSubscribers.delete(listener)}
function workspaceRefreshProjects(force=false) {
  if(!signedIn||!workspaceIsVisible())return Promise.resolve();
  if(workspaceProjectFlight?.epoch===workspaceProjectEpoch)return workspaceProjectFlight.promise;
  if(!force&&Date.now()-workspaceProjectLastAttempt<1500)return Promise.resolve();
  const flight={epoch:workspaceProjectEpoch,promise:null};workspaceProjectFlight=flight;
  flight.promise=(async()=>{
    let target;
    do {
      target=workspaceProjectsWanted;workspaceProjectLastAttempt=Date.now();const items=[];let offset=0,next=null;
      do {const count=Math.min(100,target-offset),page=await api('/projects?offset='+offset+'&limit='+count);if(!signedIn||flight.epoch!==workspaceProjectEpoch)return;items.push(...page.items);next=page.nextOffset??null;offset=next===null?target:next} while(next!==null&&items.length<target);
      if(!signedIn||flight.epoch!==workspaceProjectEpoch)return;
      workspaceProjectItems=Array.from(new Map(items.map(item=>[item.projectId,item])).values());workspaceProjectNext=next;workspaceProjectsReady=true;workspaceUpdateSidebar();
    } while(workspaceProjectsWanted>target&&signedIn&&workspaceIsVisible());
  })().finally(()=>{if(workspaceProjectFlight===flight)workspaceProjectFlight=null});
  return flight.promise;
}
async function workspaceLoadProjects(offset){workspaceProjectsWanted=offset===0?30:Math.max(workspaceProjectsWanted,(offset||0)+30);await workspaceRefreshProjects(true)}
function workspaceSetProjectListUpdater(updater){workspaceProjectListUpdater=updater;return()=>{if(workspaceProjectListUpdater===updater)workspaceProjectListUpdater=null}}
function workspaceClearProjectListUpdater(){workspaceProjectListUpdater=null}
async function workspaceRefreshTick(){if(!signedIn||!workspaceIsVisible())return;try{await workspaceRefreshProjects();await workspaceRefreshVisibleThreads();if(signedIn&&workspaceIsVisible()&&workspaceProjectListUpdater)await workspaceProjectListUpdater();if(studioEnabled)await frameTick()}catch{/* Keep existing content on transient failures. Authentication errors use api()'s sign-out path. */}finally{workspaceScheduleRefresh()}}
function workspaceScheduleRefresh(){if(workspaceRefreshTimer)clearTimeout(workspaceRefreshTimer);workspaceRefreshTimer=null;if(signedIn&&workspaceIsVisible())workspaceRefreshTimer=setTimeout(workspaceRefreshTick,5000)}
function workspaceStartRefresh(){workspaceScheduleRefresh()}
function workspaceStopRefresh(){if(workspaceRefreshTimer)clearTimeout(workspaceRefreshTimer);workspaceRefreshTimer=null;workspaceProjectEpoch++;workspaceProjectFlight=null;workspaceProjectItems=[];workspaceProjectsReady=false;workspaceProjectsWanted=30;workspaceProjectNext=null;workspaceProjectSubscribers.clear();workspaceThreadLists.clear();workspaceExpandedProjects.clear();workspaceClearProjectListUpdater()}
document.addEventListener?.('visibilitychange',()=>{if(!workspaceIsVisible()){if(workspaceRefreshTimer)clearTimeout(workspaceRefreshTimer);workspaceRefreshTimer=null}else if(signedIn)workspaceRefreshTick()});
window.addEventListener('focus',()=>{if(signedIn&&workspaceIsVisible())workspaceRefreshTick()});
