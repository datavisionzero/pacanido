const drawer=document.querySelector('dialog.editor');
const trigger=document.querySelector('[data-open-drawer]');
const status=document.querySelector('[role=status]');

function openDrawer(){
  drawer.append(status);
  drawer.showModal();
  drawer.querySelector('input, select')?.focus();
}
trigger.addEventListener('click',openDrawer);
drawer.querySelector('[data-close-drawer]').addEventListener('click',()=>drawer.close());
drawer.addEventListener('close',()=>{
  drawer.after(status);
  trigger.focus({preventScroll:true});
});
// The player opens the form itself once it knows no saved session resumes.
if(!drawer.hasAttribute('data-defer-open'))openDrawer();
