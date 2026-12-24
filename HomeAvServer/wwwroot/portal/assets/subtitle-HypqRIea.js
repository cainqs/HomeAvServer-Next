import{c as o,p as r,o as n}from"./index-CbBREFzm.js";/**
 * @license lucide-react v0.462.0 - ISC
 *
 * This source code is licensed under the ISC license.
 * See the LICENSE file in the root directory of this source tree.
 */const p=o("ExternalLink",[["path",{d:"M15 3h6v6",key:"1q9fwt"}],["path",{d:"M10 14 21 3",key:"gplh6r"}],["path",{d:"M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6",key:"a6xqqp"}]]);async function i(a){if(!a)return!1;try{const t=await r("/api/subtitle/generate",{path:a});if(t!=null&&t.ok){const s=t.video||a.split(/[\\/]/).pop()||a;return n(t.queued?`已加入字幕队列（第 ${t.position??"?"} 位）：${s}`:`已开始生成字幕：${s}`,!0),!0}const e=(t==null?void 0:t.error)||(t==null?void 0:t.msg)||"字幕生成启动失败";return n(e,!1),!1}catch(t){const e=(t==null?void 0:t.message)||"字幕生成启动失败",s=e.includes("已有字幕")?"已有字幕生成任务在运行中，请等待完成后再提交":e;return n(s,!1),!1}}export{p as E,i as g};
