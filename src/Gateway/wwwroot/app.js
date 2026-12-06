const form = document.querySelector('#upload');
const key = document.querySelector('#key');
const result = document.querySelector('#result');
const idInput = form.elements.submissionId;
const stored = JSON.parse(localStorage.getItem('vyshbuild-draft') || '{}');
for (const [name,value] of Object.entries(stored)) if (form.elements[name]) form.elements[name].value = value;
function uuid() {
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = 64 | (b[6] & 15); b[8] = 128 | (b[8] & 63);
  const hex = Array.from(b, n => n.toString(16).padStart(2,'0')).join('');
  return [hex.slice(0,8),hex.slice(8,12),hex.slice(12,16),hex.slice(16,20),hex.slice(20)].join('-');
}
function persist() {
  const data = new FormData(form); data.delete('file');
  localStorage.setItem('vyshbuild-draft',JSON.stringify(Object.fromEntries(data)));
}
if (!idInput.value) idInput.value = uuid();
persist(); form.oninput = persist;
key.value = new URLSearchParams(location.search).get('id') || idInput.value;
document.querySelector('#new').onclick = () => {
  idInput.value = uuid(); key.value = idInput.value; form.elements.file.value = ''; persist(); result.replaceChildren();
};
function add(parent,tag,text) {
  const el = document.createElement(tag); el.textContent = text; parent.append(el); return el;
}
async function request(url,options) {
  const response = await fetch(url,options); const body = await response.json();
  if (!response.ok) throw Error([body.message,body.lastConfirmedStep,body.nextAction].filter(Boolean).join(' · '));
  return body;
}
async function display(task) {
  result.textContent = 'Загрузка…';
  try {
    const card = await task; result.replaceChildren(); add(result,'h3',card.message);
    key.value = card.submissionId;
    if (card.reportStatus === 'Pending') {
      if (card.reason) add(result,'p',card.reason);
      const retry = add(result,'button','Получить результат');
      retry.onclick = () => display(request('/submissions/'+encodeURIComponent(key.value)+'/report',{method:'POST'}));
      return;
    }
    const report = await request(card.report);
    add(result,'p','Итог: '+report.score+' / 100. Начислено: '+report.rawScore+'. Штраф: '+report.penalty+'.');
    if (!report.success) for (const c of report.criteria.filter(c => c.required && !c.points)) add(result,'p',c.explanation);
    add(result,'p','Проверены файлы проекта по правилам задания. Компиляция и тесты не запускались.');
    const table = add(result,'table',''); const head = table.createTHead().insertRow();
    for (const s of ['Критерий','Наблюдение','Баллы','Пояснение']) add(head,'th',s);
    const body = table.createTBody();
    for (const c of report.criteria) {
      const row = body.insertRow();
      for (const s of [c.condition,c.observation,c.points+'/'+c.maximum,c.explanation]) add(row,'td',s);
    }
    for (const note of report.notes) add(result,'p',note);
    add(result,'p','README: '+report.measurements.readmeCategory+' · Исходников: '+report.measurements.sourceFiles);
    add(result,'a','Скачать исходники').href = card.file;
  } catch(error) { add(result,'p',error.message); }
}
function lookup() { return display(request('/submissions/'+encodeURIComponent(key.value))); }
document.querySelector('#lookup').onsubmit = e => { e.preventDefault(); lookup(); };
form.onsubmit = e => {
  e.preventDefault(); persist();
  const data = new FormData(form);
  if (!form.elements.file.files.length) data.delete('file');
  const path = e.submitter?.value === 'continue' ? '/submissions/'+encodeURIComponent(idInput.value)+'/continue' : '/submissions';
  display(request(path,{method:'POST',body:data}));
};
if (new URLSearchParams(location.search).has('id')) lookup();
