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
function workspaceUpdateSidebar() {
  workspaceReconcileRows($('projects'),workspaceProjectItems,item=>item.projectId,
    ()=>{const link=node('a',undefined,'nav-link');link.append(node('strong'));return link},
    (link,project)=>{link.href=fragment('project',project.projectId);link.children[0].textContent=project.name;link.title=project.name+(project.branch?' · '+project.branch:'');const parts=location.hash.slice(1).split('/').map(decodeURIComponent);if(parts[0]==='project'&&parts[1]===project.projectId)link.setAttribute('aria-current','page');else link.removeAttribute('aria-current')},
    'No projects yet. Projects created by your connected agents appear here.');
  projectOffset=workspaceProjectNext;$('more-projects').hidden=workspaceProjectNext===null;
  for(const listener of workspaceProjectSubscribers)if(listener(workspaceOverviewProjects())===false)workspaceProjectSubscribers.delete(listener);
}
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
async function workspaceRefreshTick(){if(!signedIn||!workspaceIsVisible())return;try{await workspaceRefreshProjects();if(signedIn&&workspaceIsVisible()&&workspaceProjectListUpdater)await workspaceProjectListUpdater()}catch{/* Keep existing content on transient failures. Authentication errors use api()'s sign-out path. */}finally{workspaceScheduleRefresh()}}
function workspaceScheduleRefresh(){if(workspaceRefreshTimer)clearTimeout(workspaceRefreshTimer);workspaceRefreshTimer=null;if(signedIn&&workspaceIsVisible())workspaceRefreshTimer=setTimeout(workspaceRefreshTick,5000)}
function workspaceStartRefresh(){workspaceScheduleRefresh()}
function workspaceStopRefresh(){if(workspaceRefreshTimer)clearTimeout(workspaceRefreshTimer);workspaceRefreshTimer=null;workspaceProjectEpoch++;workspaceProjectFlight=null;workspaceProjectItems=[];workspaceProjectsReady=false;workspaceProjectsWanted=30;workspaceProjectNext=null;workspaceProjectSubscribers.clear();workspaceClearProjectListUpdater()}
document.addEventListener?.('visibilitychange',()=>{if(!workspaceIsVisible()){if(workspaceRefreshTimer)clearTimeout(workspaceRefreshTimer);workspaceRefreshTimer=null}else if(signedIn)workspaceRefreshTick()});
window.addEventListener('focus',()=>{if(signedIn&&workspaceIsVisible())workspaceRefreshTick()});
