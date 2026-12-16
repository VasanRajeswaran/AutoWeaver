namespace AutoWeaver.Services.Recipes;

// Ephemeral read-only evidence, shared by Studio and Background. Never serialized
// into a workflow or report: field values and API responses are deliberately absent.
internal sealed record RecipeControl(string TargetIdentity, string Tag, string Role, string Name,
    string GroupIdentity, string GroupName, string FormIdentity, string Type,
    bool Interactive, bool Editable, bool Scrollable, bool Enabled);
internal sealed record RecipeInventory(RecipeControl[] Items, bool Complete, int NodesScanned, int UninspectedFrames);
internal static class RecipePageInventory
{
    internal static bool Same(RecipeInventory? a, RecipeInventory? b) =>
        a==null ? b==null : b!=null && a.Complete==b.Complete && a.UninspectedFrames==b.UninspectedFrames && a.Items.SequenceEqual(b.Items);

    // Scroll containers are navigation aids, not action identity. Their appearance
    // can change after pacing/layout without changing any interactive control.
    internal static bool SameActionContext(RecipeInventory? a, RecipeInventory? b) =>
        a==null ? b==null : b!=null && a.Complete==b.Complete && a.UninspectedFrames==b.UninspectedFrames &&
        a.Items.Where(x=>x.Interactive).Select(x=>x with {Scrollable=false})
            .SequenceEqual(b.Items.Where(x=>x.Interactive).Select(x=>x with {Scrollable=false}));

    internal const string Script = """
    () => {
      const key=Symbol.for('autoweaver.recipe.targets'),ids=window[key]??(window[key]={map:new WeakMap(),next:1});
      const id=e=>{let n=ids.map.get(e);if(!n){n=String(ids.next++);ids.map.set(e,n);}return n;};
      const text=s=>String(s||'').replace(/\s+/g,' ').trim().slice(0,200);
      const parent=e=>e.parentElement||e.getRootNode()?.host||null;
      const closest=(e,selector)=>{for(let p=parent(e);p;p=parent(p))if(p.matches(selector))return p;return null;};
      const labelText=e=>{
        if(!e)return '';let result='';
        const walker=document.createTreeWalker(e,NodeFilter.SHOW_TEXT,{acceptNode:n=>n.parentElement?.closest('textarea,select,[contenteditable]:not([contenteditable=false]),[role=textbox],[role=searchbox]')?NodeFilter.FILTER_REJECT:NodeFilter.FILTER_ACCEPT});let node;
        while(result.length<200&&(node=walker.nextNode()))result+=node.nodeValue+' ';
        return text(result);
      };
      const named=(e,contextOnly=false)=>{
        if(!e)return '';
        const refs=(e.getAttribute('aria-labelledby')||'').split(/\s+/).filter(Boolean).slice(0,32);
        const referenced=refs.map(k=>labelText(e.getRootNode().getElementById?.(k))).join(' ');
        const labels=Array.from(e.labels||[]).slice(0,16).map(labelText).join(' ');
        const editable=e.matches('input,textarea,select,[contenteditable]:not([contenteditable=false]),[role=textbox],[role=searchbox]');
        const buttonValue=e.matches('input[type=button],input[type=submit],input[type=reset]')?e.value:'';
        return text(referenced||e.getAttribute('aria-label')||labels||buttonValue||e.getAttribute('alt')||e.getAttribute('title')||e.getAttribute('placeholder')||(!editable&&!contextOnly?labelText(e):''));
      };
      const items=[],roots=[document];let scanned=0,complete=true,frames=0;const started=performance.now();
      outer:for(let i=0;i<roots.length;i++) {
        const walk=document.createTreeWalker(roots[i],NodeFilter.SHOW_ELEMENT);let e;
        while(e=walk.nextNode()) {
          if(++scanned>20000 || (scanned%128===0 && performance.now()-started>500)){complete=false;break outer;}
          if(e.shadowRoot)roots.push(e.shadowRoot);
          const style=getComputedStyle(e),rendered=!!e.getClientRects().length&&style.visibility!=='hidden'&&style.visibility!=='collapse';
          const labelled=Array.from(e.labels||[]).some(l=>l.getClientRects().length&&getComputedStyle(l).visibility!=='hidden');
          if(!rendered&&!labelled)continue;
          if(e.matches('iframe,frame')){frames++;continue;}
          const tag=e.tagName.toLowerCase(),type=(e.getAttribute('type')||'').toLowerCase();
          if(tag==='input'&&type==='hidden')continue;
          const role=e.getAttribute('role')|| (tag==='button'?'button':tag==='a'&&e.hasAttribute('href')?'link':tag==='select'?'combobox':tag==='textarea'?'textbox':tag==='input'?(['radio','checkbox'].includes(type)?type:['button','submit','reset'].includes(type)?'button':type==='range'?'slider':type==='hidden'?'':'textbox'):'');
          const editable=e.matches('textarea,select,[contenteditable]:not([contenteditable=false]),[role=textbox],[role=searchbox]')||tag==='input'&&!['button','submit','reset','checkbox','radio','hidden','file','image'].includes(type);
          const interactive=editable||e.matches('button,input:not([type=hidden]),select,textarea,a[href],summary,label[for],[onclick],[tabindex]')||['button','link','checkbox','radio','switch','combobox','option','slider','spinbutton','tab','menuitem','menuitemcheckbox','menuitemradio','treeitem'].includes(role)||style.cursor==='pointer';
          const scrollable=rendered&&(e===document.scrollingElement||/(auto|scroll|overlay)/.test(style.overflowY+' '+style.overflowX))&&(e.scrollHeight>e.clientHeight+1||e.scrollWidth>e.clientWidth+1);
          if(!interactive&&!scrollable)continue;
          if(items.length>=4096){complete=false;break outer;}
          const group=closest(e,'fieldset,[role=radiogroup],[role=group]'),form=e.form||closest(e,'form,[role=form]');
          const groupName=group?.matches('fieldset')?labelText(group.querySelector(':scope > legend')):named(group,true);
          const control=e.matches('label')&&e.control?e.control:e;
          items.push({TargetIdentity:id(control),Tag:tag,Role:role,Name:interactive?named(e):text(e.getAttribute('aria-label')||e.getAttribute('title')),GroupIdentity:group?id(group):'',GroupName:groupName||'',FormIdentity:form?id(form):'',Type:type,Interactive:interactive,Editable:editable,Scrollable:scrollable,Enabled:!e.matches(':disabled,[inert],[aria-disabled=true]')&&!closest(e,'[inert],[aria-disabled=true]')});
        }
      }
      // A label and its input intentionally share an identity. Keep the input's
      // semantics while retaining scroll-container entries independently.
      const unique=new Map();for(const item of items){const old=unique.get(item.TargetIdentity);if(!old||old.Tag==='label')unique.set(item.TargetIdentity,item);}
      return {Items:Array.from(unique.values()),Complete:complete,NodesScanned:scanned,UninspectedFrames:frames};
    }
    """;
}
