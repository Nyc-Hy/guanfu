window.wbTheme = (function () {
    var key = 'wb-theme';

    function apply(theme) {
        if (theme === 'light') {
            document.documentElement.setAttribute('data-theme', 'light');
        } else {
            document.documentElement.removeAttribute('data-theme');
        }
    }

    function get() {
        try {
            return localStorage.getItem(key) || 'dark';
        } catch (e) {
            return 'dark';
        }
    }

    function set(theme) {
        try {
            localStorage.setItem(key, theme);
        } catch (e) {
            // 隐私模式下写不了 localStorage —— 主题这次生效就行，不持久化
        }
        apply(theme);
    }

    function toggle() {
        var next = get() === 'light' ? 'dark' : 'light';
        set(next);
        return next;
    }

    return { key: key, apply: apply, get: get, set: set, toggle: toggle };
})();

// 下拉菜单摆位。
//
// 菜单不能待在表格单元格里：表格包在 .wb-table-scroll 里（overflow:auto），
// 绝对定位的菜单会被容器裁掉 —— 最后一行点开就只剩一条边。
// 所以菜单渲染在表格外层，用 fixed 定位到触发按钮旁边；下方放不下就往上翻。
window.wbPositionMenu = function (menuId, anchorId) {
    var menu = document.getElementById(menuId);
    var anchor = document.getElementById(anchorId);

    if (!menu || !anchor) {
        return;
    }

    menu.style.position = 'fixed';
    menu.style.top = '0px';
    menu.style.left = '0px';

    var rect = anchor.getBoundingClientRect();
    var height = menu.offsetHeight;
    var width = menu.offsetWidth;
    var top = rect.bottom + 4;

    if (top + height > window.innerHeight - 8) {
        top = Math.max(8, rect.top - height - 4);
    }

    var left = rect.left;
    if (left + width > window.innerWidth - 8) {
        left = Math.max(8, window.innerWidth - width - 8);
    }

    menu.style.top = top + 'px';
    menu.style.left = left + 'px';
};

document.addEventListener('submit', async function (event) {
    const form = event.target;
    if (form.id !== 'wb-login') {
        return;
    }

    event.preventDefault();
    const button = form.querySelector('button');
    const error = form.querySelector('[role="alert"]');
    const fields = new FormData(form);
    button.disabled = true;
    error.hidden = true;

    try {
        const result = await fetch('/api/auth/login', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                userName: fields.get('userName'),
                password: fields.get('password')
            })
        });

        if (result.ok) {
            const target = new URL(form.dataset.returnUrl || '/', window.location.origin);
            window.location.assign(target.origin === window.location.origin ? target.href : '/');
            return;
        }

        error.textContent = result.status === 401 ? '用户名或密码不对。' : '登录没成功，稍后再试。';
    } catch {
        error.textContent = '登录没成功，稍后再试。';
    } finally {
        error.hidden = !error.textContent;
        button.disabled = false;
    }
});

window.guanfuRecap = {
    markRead(key, position) {
        const current = localStorage.getItem(key);
        if (current === null || !/^\d+$/.test(current) || BigInt(current) < BigInt(position)) {
            localStorage.setItem(key, position);
        }
    }
};

// 远程访问时人工凭证是粘贴进来的（PageTokenGate 验证通过后交到这儿）。
// 浏览器自己发起的写请求（导出这类下载）拿不到页面里的 Blazor 电路，只能自己带上。
// 存在 sessionStorage：只在这一页、这一关着的时候有效，不写进 localStorage 长期留着。
window.wbHumanToken = {
    key: 'wb-human-token',
    set(token) {
        try {
            sessionStorage.setItem(this.key, token);
        } catch (e) {
            // 隐私模式下写不了：这次导出还是走 Cookie（本机直连时 Cookie 本来就在）
        }
    },
    get() {
        try {
            return sessionStorage.getItem(this.key) || '';
        } catch (e) {
            return '';
        }
    }
};

// 下载一个文件（产物、原件）。
//
// 不直接把页面带去那个地址：原件不在了、没权限的时候，服务端给的是 4xx —— 跳过去人看到的就是
// 一页报错，观复的页面也跟着没了。所以先取回来看成没成，成了再交给浏览器存。
// 成功返回 null；失败返回原因（页面拿去飘提示）。
//
// 第三个参数可选：{ method: 'POST', body: '…' } —— 导出这类要带请求体、又要人工凭证的下载。
window.guanfuDownload = async function (url, fallbackName, options) {
    const init = { credentials: 'same-origin' };
    const headers = {};
    if (options && options.method) {
        init.method = options.method;
        if (options.body) {
            headers['Content-Type'] = 'application/json';
            init.body = options.body;
        }
    }

    // 本机直连走 Cookie；远程访问时凭证是粘贴的，Cookie 里没有 —— 带上请求头，否则导出必 401
    const token = window.wbHumanToken ? window.wbHumanToken.get() : '';
    if (token) {
        headers['X-Guanfu-Human-Token'] = token;
    }

    if (Object.keys(headers).length > 0) {
        init.headers = headers;
    }

    let response;
    try {
        response = await fetch(url, init);
    } catch {
        return '下载没成功：连不上观复。';
    }

    if (!response.ok) {
        let message = '';
        try {
            message = (await response.json()).error || '';
        } catch {
            // 正文不是 JSON：只有状态码可说
        }
        return message || '下载没成功（' + response.status + '）。';
    }

    const blob = await response.blob();

    // 文件名以服务端给的为准（中文、空格都在 filename* 里）；解不出来才用页面上那个。
    const disposition = response.headers.get('Content-Disposition') || '';
    const encoded = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
    const plain = /filename="?([^";]+)"?/i.exec(disposition);
    let name = fallbackName;
    try {
        name = encoded ? decodeURIComponent(encoded[1]) : (plain ? plain[1] : fallbackName);
    } catch {
        name = fallbackName;
    }

    const anchor = document.createElement('a');
    anchor.href = URL.createObjectURL(blob);
    anchor.download = name;
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    setTimeout(function () { URL.revokeObjectURL(anchor.href); }, 10000);
    return null;
};

// 发一个 JSON POST（带人工凭证：本机走 Cookie，远程走页面里存的那份）。
// 返回 JSON 字符串：{ ok, error, path, directory, fileName } —— 页面自己解析，不抛。
window.guanfuRequestJson = async function (method, url, body) {
    const headers = { 'Content-Type': 'application/json' };
    const token = window.wbHumanToken ? window.wbHumanToken.get() : '';
    if (token) {
        headers['X-Guanfu-Human-Token'] = token;
    }

    try {
        const response = await fetch(url, {
            method: method || 'POST',
            credentials: 'same-origin',
            headers: headers,
            body: body || '{}'
        });
        let data = null;
        try {
            data = await response.json();
        } catch {
            // 正文不是 JSON：下面按状态码给原因
        }

        if (!response.ok) {
            return JSON.stringify({ ok: false, error: (data && data.error) || ('请求没成功（' + response.status + '）。') });
        }

        return JSON.stringify(Object.assign({ ok: true }, data || {}));
    } catch {
        return JSON.stringify({ ok: false, error: '连不上观复。' });
    }
};

window.guanfuPostJson = function (url, body) {
    return window.guanfuRequestJson('POST', url, body);
};
