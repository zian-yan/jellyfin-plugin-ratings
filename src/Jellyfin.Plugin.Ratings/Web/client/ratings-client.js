/*
 * Jellyfin Ratings 客户端脚本（服务端插件版）
 * 只做「取数 → 渲染 → 隐藏内置评分」：数据来自同源 /Ratings/v1，密钥与缓存都在服务端。
 *
 * 性能与防泄漏策略：
 *   1. 脚本加载即预取 /v1/config，路由进入详情页即刻并发拉取评分，不等待 DOM 锚点就绪；
 *   2. 内存 Map + localStorage 有界 LRU 双级缓存：新鲜命中零请求，过期命中先秒渲染再静默校验；
 *   3. partial 部分结果立即展示并在 1.5s 后静默补刷完整数据，签名未变不重建 DOM；
 *   4. 无常驻 setInterval；MutationObserver 仅在详情页守护窗口内按需启停，离页或切后台即断开；
 *   5. 每次请求绑定 AbortController 与单调 requestSeq，切页立即中止旧请求并回收全部定时器。
 */
(function () {
    'use strict';

    if (window.__jellyfinRatingsLoaded) {
        return;
    }
    window.__jellyfinRatingsLoaded = true;

    // 兜底版本号：拿到 /v1/config 后用服务端 PluginVersion 覆盖，避免脚本内常量与插件版本漂移
    var VERSION = '1.3.0';
    var API = 'Ratings/v1';
    var CONTAINER_CLASS = 'jf-ratings-container';
    var HIDE_SOFT_CLASS = 'jf-hide-soft';
    var HIDE_HARD_CLASS = 'jf-hide-hard';
    var STYLE_ID = 'jf-ratings-style';

    var CLIENT_CACHE_MAX = 300;
    var CLIENT_FRESH_TTL = 10 * 60 * 1000;
    var CLIENT_STALE_TTL = 24 * 60 * 60 * 1000;
    var STORAGE_INDEX_KEY = 'jfr:v2:idx';
    var STORAGE_ITEM_PREFIX = 'jfr:v2:d:';

    var BUILTIN_GUARD_MS = 8000;
    var PARTIAL_REFRESH_DELAY = 1500;
    var OBSERVER_GUARD_MS = 6000;
    var RETRY_DELAYS = [120, 300, 700, 1500];
    var MAX_ATTEMPTS = 12;

    // 详情页元信息盒子：优先只认这两个 class，Jellyfin 各版本都在用
    var BOX_SELECTOR = '.itemMiscInfo.itemMiscInfo-primary, .itemMiscInfo';

    // 内置评分元素：盒子里有它，才说明这是「真正渲染出来的」详情页
    var RATING_CHIP_SELECTOR =
        'div.starRatingContainer.mediaInfoItem, div.mediaInfoItem.mediaInfoCriticRating,' +
        'div.mediaInfoItem.mediaInfoOfficialRating';

    // 没有 .itemMiscInfo 时的兜底插入点（新 UI / 改版后）
    var FALLBACK_SELECTORS = [
        '.mediaInfoList',
        '.detailPagePrimaryContainer .mediaInfoList',
        '.mediaInfoItem.mediaInfoOfficialRating',
        '.starRatingContainer',
        '.detailPagePrimaryContent'
    ];

    var HIDE_HARD = 1;
    var HIDE_SOFT = 2;

    var memoryCache = typeof Map === 'function' ? new Map() : null;
    var observer = null;
    var observerActive = false;

    var state = {
        config: null,
        configPromise: null,
        activeItemId: null,
        renderedItemId: null,
        renderedSig: null,
        pendingItemId: null,
        warnedItemId: null,
        dataItemId: null,
        currentData: null,
        partialRefreshed: false,
        attempts: 0,
        requestSeq: 0,
        abortController: null,
        timers: {
            scan: null,
            guard: null,
            mount: null,
            partial: null,
            observerStop: null
        }
    };

    function debug() {
        if (!window.__jellyfinRatingsDebug) {
            return;
        }
        var args = Array.prototype.slice.call(arguments);
        args.unshift('[Ratings]');
        console.log.apply(console, args);
    }

    function clearTimer(name) {
        var id = state.timers[name];
        if (id !== null) {
            window.clearTimeout(id);
            state.timers[name] = null;
        }
    }

    function clearAllTimers() {
        clearTimer('scan');
        clearTimer('guard');
        clearTimer('mount');
        clearTimer('partial');
        clearTimer('observerStop');
    }

    function abortActiveFetch() {
        if (state.abortController) {
            try {
                state.abortController.abort();
            } catch (e) {
            }
            state.abortController = null;
        }
        state.pendingItemId = null;
    }

    function stopObserver() {
        clearTimer('observerStop');
        if (observer && observerActive) {
            try {
                observer.disconnect();
            } catch (e) {
            }
            observerActive = false;
        }
    }

    function scheduleObserverAutoStop() {
        clearTimer('observerStop');
        if (!observerActive) {
            return;
        }
        state.timers.observerStop = window.setTimeout(function () {
            state.timers.observerStop = null;
            if (!state.activeItemId) {
                stopObserver();
                return;
            }
            var settled = state.renderedItemId === state.activeItemId
                && !state.pendingItemId
                && state.timers.partial === null
                && !!currentContainer();
            if (settled) {
                stopObserver();
                debug('详情页已稳定，自动断开 MutationObserver');
            }
        }, OBSERVER_GUARD_MS);
    }

    function startObserver() {
        if (!window.MutationObserver || document.hidden) {
            return;
        }
        var root = document.body || document.documentElement;
        if (!root) {
            return;
        }
        if (!observer) {
            observer = new MutationObserver(function () {
                if (!state.activeItemId || document.hidden) {
                    stopObserver();
                    return;
                }
                scheduleCheck(80);
            });
        }
        if (!observerActive) {
            try {
                observer.observe(root, { childList: true, subtree: true });
                observerActive = true;
            } catch (e) {
                observerActive = false;
            }
        }
        scheduleObserverAutoStop();
    }

    function ensureStyle() {
        if (document.getElementById(STYLE_ID)) {
            return;
        }
        var style = document.createElement('style');
        style.id = STYLE_ID;
        style.textContent =
            '.' + HIDE_SOFT_CLASS + '{visibility:hidden !important}' +
            '.' + HIDE_HARD_CLASS + '{visibility:hidden !important;color:transparent !important;font-size:0 !important}';
        (document.head || document.documentElement).appendChild(style);
    }

    /**
     * 元素是否真的能被用户看到。
     * Jellyfin 把旧页面留在 DOM 里（display:none），所以「存在」不等于「可见」。
     */
    function isVisible(element) {
        if (!element || element.isConnected === false) {
            return false;
        }
        if (typeof element.getClientRects === 'function' && element.getClientRects().length === 0) {
            return false;
        }
        var style = window.getComputedStyle ? window.getComputedStyle(element) : null;
        if (style) {
            if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse') {
                return false;
            }
            if (style.opacity !== '' && Number(style.opacity) === 0) {
                return false;
            }
        }
        return true;
    }

    function hasRatingChip(box) {
        try {
            return !!box.querySelector(RATING_CHIP_SELECTOR);
        } catch (e) {
            return false;
        }
    }

    /**
     * 选出当前真正在显示的详情页元信息盒子。
     * 判据顺序：可见 + 含内置评分 → 可见 → 最后一个（新插入的页面通常在后面）。
     */
    function getActiveDetailsBox() {
        var boxes = document.querySelectorAll(BOX_SELECTOR);
        if (!boxes || !boxes.length) {
            return null;
        }

        var i;
        for (i = 0; i < boxes.length; i++) {
            if (isVisible(boxes[i]) && hasRatingChip(boxes[i])) {
                return boxes[i];
            }
        }

        for (i = 0; i < boxes.length; i++) {
            if (isVisible(boxes[i])) {
                return boxes[i];
            }
        }

        // 全都不可见时不硬撑，交给 render 的可见性校验决定是否重试
        return null;
    }

    function apiUrl(path) {
        if (window.ApiClient && typeof window.ApiClient.getUrl === 'function') {
            try {
                return window.ApiClient.getUrl(path);
            } catch (e) {
                debug('ApiClient.getUrl 失败，回退到根路径', e);
            }
        }
        return '/' + path;
    }

    function tokenValue() {
        try {
            var client = window.ApiClient;
            return client && typeof client.accessToken === 'function' ? client.accessToken() : null;
        } catch (e) {
            return null;
        }
    }

    /**
     * 数据接口默认要求登录态（见插件设置里的「API 需要登录态」）。
     * 原生 fetch 不会像 ApiClient.fetch 那样自动带 token，必须显式补上；
     * logo 与 client.js 是静态资源，走匿名通道，不在这里处理。
     */
    function authHeaders() {
        var headers = {};
        var token = tokenValue();
        if (token) {
            // 与 Jellyfin Web 自身 ApiClient 用的格式一致
            headers['Authorization'] = 'MediaBrowser Token="' + token + '"';
        }
        return headers;
    }

    /**
     * 从当前 URL 里取条目 ID，兼容三种情况：
     *   1. hash 路由：#/details?id=xxxx
     *   2. 路径路由：/details/xxxx 或 /details/xxxx/...
     *   3. 任意位置出现的 32 位 GUID 片段
     */
    function currentItemId() {
        var href = '';
        try {
            href = location.href || '';
        } catch (e) {
            return null;
        }

        var match = href.match(/[?&#]id=([0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F-]{27})/);
        if (match) {
            return match[1];
        }

        match = href.match(/\/([0-9a-fA-F]{32})(?:[/?#]|$)/);
        return match ? match[1] : null;
    }

    function loadConfig() {
        if (state.config) {
            return Promise.resolve(state.config);
        }
        if (state.configPromise) {
            return state.configPromise;
        }
        state.configPromise = fetch(apiUrl(API + '/config'), { credentials: 'same-origin', headers: authHeaders() })
            .then(function (response) { return response.ok ? response.json() : {}; })
            .then(function (config) {
                state.config = config || {};
                if (state.config.pluginVersion) {
                    VERSION = state.config.pluginVersion;
                }
                if (window.jellyfinRatings) {
                    window.jellyfinRatings.version = VERSION;
                }
                return state.config;
            })
            .catch(function () {
                state.configPromise = null;
                return {};
            });
        return state.configPromise;
    }

    function configSignature() {
        var cfg = state.config;
        if (!cfg) {
            return '';
        }
        var sources = Array.isArray(cfg.sources) ? cfg.sources.join(',') : '';
        return (cfg.pluginVersion || '') + '|' + (cfg.maxRatingsPerItem || 6) + '|' + sources;
    }

    /**
     * 取评分。401 时换 api_key 查询参数再来一次——
     * 某些版本/反代会把 Authorization 头丢掉，留一条可用的退路。
     */
    function fetchRatings(itemId, signal) {
        var url = apiUrl(API + '/item/' + itemId);
        var opts = { credentials: 'same-origin', headers: authHeaders() };
        if (signal) {
            opts.signal = signal;
        }

        return fetch(url, opts)
            .then(function (response) {
                if (response.status !== 401) {
                    return response;
                }

                var token = tokenValue();
                if (!token) {
                    return response;
                }

                debug('数据接口 401，改用 api_key 查询参数重试');
                var separator = url.indexOf('?') >= 0 ? '&' : '?';
                var retryOpts = { credentials: 'same-origin' };
                if (signal) {
                    retryOpts.signal = signal;
                }
                return fetch(url + separator + 'api_key=' + encodeURIComponent(token), retryOpts);
            });
    }

    /** 所有可见的评分容器（正常情况下只应有一个）。 */
    function currentContainer() {
        var nodes = document.querySelectorAll('.' + CONTAINER_CLASS);
        for (var i = 0; i < nodes.length; i++) {
            if (isVisible(nodes[i])) {
                return nodes[i];
            }
        }
        return null;
    }

    /** 清掉插在隐藏/已废弃页面里的容器，避免它们冒充「已渲染」。 */
    function dropInvisibleContainers() {
        Array.prototype.forEach.call(document.querySelectorAll('.' + CONTAINER_CLASS), function (node) {
            if (!isVisible(node)) {
                node.remove();
            }
        });
    }

    function findAnchor() {
        var box = getActiveDetailsBox();
        if (box) {
            return { host: box, inside: true, box: box };
        }

        for (var i = 0; i < FALLBACK_SELECTORS.length; i++) {
            var element = document.querySelector(FALLBACK_SELECTORS[i]);
            if (!element || !isVisible(element)) {
                continue;
            }

            var inside = element.classList
                && (element.classList.contains('itemMiscInfo') || element.classList.contains('mediaInfoList'));
            return { host: element, inside: inside, box: null };
        }

        return null;
    }

    function ensureContainer(anchor, itemId) {
        var scope = anchor.host;
        var existing = null;
        try {
            existing = scope.querySelector ? scope.querySelector('.' + CONTAINER_CLASS) : null;
        } catch (e) {
            existing = null;
        }

        // 其它条目/其它页面残留的容器先清掉，避免同屏出现两套评分
        Array.prototype.forEach.call(document.querySelectorAll('.' + CONTAINER_CLASS), function (node) {
            if (node !== existing) {
                node.remove();
            }
        });

        if (existing) {
            existing.setAttribute('data-jf-itemid', itemId);
            return existing;
        }

        var container = document.createElement('div');
        // mediaInfoItem：直接用 Jellyfin 自己的样式（间距、字号、对齐），比手写 cssText 更贴合
        container.className = 'mediaInfoItem ' + CONTAINER_CLASS;
        container.setAttribute('data-jf-itemid', itemId);
        container.style.cssText = 'display:inline-flex;align-items:center;flex-wrap:wrap;margin-left:6px;';

        if (anchor.inside) {
            anchor.host.appendChild(container);
        } else if (anchor.host.parentNode) {
            anchor.host.insertAdjacentElement('afterend', container);
        } else {
            anchor.host.appendChild(container);
        }

        return container;
    }

    /**
     * mode: HIDE_SOFT 软隐藏（等数据）/ HIDE_HARD 硬隐藏（已有外部评分）/ 0 恢复
     * 作用域必须是「当前显示的那个盒子」：全局隐藏会把别的（隐藏）页面一起改，
     * 一旦我们的容器插错位置，就会出现原始评分没了、插件评分也没出现。
     */
    function setBuiltInHidden(scope, mode) {
        var targets = (scope || document).querySelectorAll(RATING_CHIP_SELECTOR);
        Array.prototype.forEach.call(targets, function (element) {
            element.classList.remove(HIDE_SOFT_CLASS);
            element.classList.remove(HIDE_HARD_CLASS);
            if (mode === HIDE_SOFT) {
                element.classList.add(HIDE_SOFT_CLASS);
            } else if (mode === HIDE_HARD) {
                element.classList.add(HIDE_HARD_CLASS);
            }
        });
    }

    function readStorageIndex() {
        try {
            var raw = window.localStorage.getItem(STORAGE_INDEX_KEY);
            if (!raw) {
                return [];
            }
            var parsed = JSON.parse(raw);
            return Array.isArray(parsed) ? parsed : [];
        } catch (e) {
            return [];
        }
    }

    function writeStorageIndex(index) {
        try {
            window.localStorage.setItem(STORAGE_INDEX_KEY, JSON.stringify(index));
        } catch (e) {
        }
    }

    function removeStorageItem(itemId) {
        try {
            window.localStorage.removeItem(STORAGE_ITEM_PREFIX + itemId);
        } catch (e) {
        }
    }

    function touchMemoryCache(itemId, entry) {
        if (!memoryCache) {
            return;
        }
        if (memoryCache.has(itemId)) {
            memoryCache.delete(itemId);
        }
        memoryCache.set(itemId, entry);
        while (memoryCache.size > CLIENT_CACHE_MAX) {
            var oldestKey = memoryCache.keys().next().value;
            memoryCache.delete(oldestKey);
        }
    }

    function evaluateCacheEntry(itemId, entry) {
        if (!entry || !entry.t || !entry.d) {
            return null;
        }
        var age = Date.now() - entry.t;
        if (age > CLIENT_STALE_TTL) {
            if (memoryCache) {
                memoryCache.delete(itemId);
            }
            removeStorageItem(itemId);
            return null;
        }
        var sig = configSignature();
        var sigMatches = !sig || !entry.sig || entry.sig === sig;
        var isFresh = age <= CLIENT_FRESH_TTL && !entry.d.partial && sigMatches;
        return { d: entry.d, isFresh: isFresh };
    }

    function readClientCache(itemId) {
        if (memoryCache && memoryCache.has(itemId)) {
            var memEntry = memoryCache.get(itemId);
            var memEval = evaluateCacheEntry(itemId, memEntry);
            if (memEval) {
                touchMemoryCache(itemId, memEntry);
                return memEval;
            }
        }

        try {
            var raw = window.localStorage.getItem(STORAGE_ITEM_PREFIX + itemId);
            if (!raw) {
                return null;
            }
            var parsed = JSON.parse(raw);
            var evaluated = evaluateCacheEntry(itemId, parsed);
            if (!evaluated) {
                return null;
            }
            touchMemoryCache(itemId, parsed);
            return evaluated;
        } catch (e) {
            return null;
        }
    }

    function writeClientCache(itemId, data) {
        if (!data || !data.ratings || !data.ratings.length || data.partial === true) {
            return;
        }

        var entry = { t: Date.now(), sig: configSignature(), d: data };
        touchMemoryCache(itemId, entry);

        var serialized;
        try {
            serialized = JSON.stringify(entry);
        } catch (e) {
            return;
        }

        var index = readStorageIndex();
        var existingPos = index.indexOf(itemId);
        if (existingPos >= 0) {
            index.splice(existingPos, 1);
        }
        index.push(itemId);

        while (index.length > CLIENT_CACHE_MAX) {
            var evicted = index.shift();
            if (evicted) {
                removeStorageItem(evicted);
            }
        }

        try {
            window.localStorage.setItem(STORAGE_ITEM_PREFIX + itemId, serialized);
            writeStorageIndex(index);
        } catch (e) {
            // 存储配额满时淘汰最旧的一批并重试一次；隐私模式静默忽略
            try {
                var dropCount = Math.min(50, Math.max(1, index.length - 1));
                for (var i = 0; i < dropCount; i++) {
                    var dropped = index.shift();
                    if (dropped && dropped !== itemId) {
                        removeStorageItem(dropped);
                    }
                }
                window.localStorage.setItem(STORAGE_ITEM_PREFIX + itemId, serialized);
                writeStorageIndex(index);
            } catch (retryError) {
            }
        }
    }

    function clearClientCache() {
        if (memoryCache) {
            memoryCache.clear();
        }
        var index = readStorageIndex();
        for (var i = 0; i < index.length; i++) {
            removeStorageItem(index[i]);
        }
        try {
            window.localStorage.removeItem(STORAGE_INDEX_KEY);
        } catch (e) {
        }
    }

    function badgeLogo(source, badges) {
        if (!badges || !badges.length) {
            return null;
        }
        if (source === 'Rotten Tomatoes' && badges.indexOf('tomatoes_certified') >= 0) {
            return 'rotten-tomatoes-certified';
        }
        if (source === 'Popcornmeter' && badges.indexOf('audience_certified') >= 0) {
            return 'roten_tomatoes_ver';
        }
        if (source === 'Metacritic' && badges.indexOf('metacritic_must_see') >= 0) {
            return 'metacriticms';
        }
        return null;
    }

    function ratingSignature(data, config) {
        var ratings = (data && data.ratings) || [];
        var limit = Math.max(1, Math.min((config && config.maxRatingsPerItem) || 6, 20));
        var badges = (data && data.badges) || [];
        var parts = [];
        var count = Math.min(ratings.length, limit);
        for (var i = 0; i < count; i++) {
            var r = ratings[i];
            var logo = badgeLogo(r.source, badges) || r.logo || '';
            parts.push((r.source || '') + ':' + (r.display || '') + ':' + logo);
        }
        return parts.join('|') + '#' + ((data && data.message) || '');
    }

    /**
     * 渲染并返回是否真的显示出来了。
     * 返回 false 时调用方不得隐藏内置评分——否则会出现「原始评分没了、插件评分也没出现」。
     */
    function render(data, anchor, itemId) {
        if (!anchor) {
            return false;
        }

        var config = state.config || {};
        var sig = ratingSignature(data, config);

        // 已经在当前可见盒子内渲染过相同内容：跳过 DOM 重建，避免后台校验引发二次闪烁
        var existingVisible = currentContainer();
        if (existingVisible
            && existingVisible.getAttribute('data-jf-itemid') === itemId
            && state.renderedItemId === itemId
            && state.renderedSig === sig
            && (!anchor.box || anchor.box.contains(existingVisible))) {
            var alreadyHasData = existingVisible.querySelector('img') !== null;
            if (config.hideBuiltInRatings !== false) {
                setBuiltInHidden(anchor.box || document, alreadyHasData ? HIDE_HARD : 0);
            }
            return true;
        }

        var container = ensureContainer(anchor, itemId);
        container.innerHTML = '';

        var ratings = (data && data.ratings) || [];
        var limit = Math.max(1, Math.min(config.maxRatingsPerItem || 6, 20));
        var badges = (data && data.badges) || [];

        ratings.slice(0, limit).forEach(function (rating) {
            var logo = badgeLogo(rating.source, badges) || rating.logo;
            if (!logo) {
                return;
            }

            var img = document.createElement('img');
            img.src = apiUrl(API + '/logo/' + encodeURIComponent(logo));
            img.alt = rating.source;
            img.style.cssText = 'height:1.5em;margin-right:4px;vertical-align:middle;';
            if (config.showSourceTooltip !== false) {
                img.title = rating.source + (rating.display ? ': ' + rating.display : '');
            }

            var value = document.createElement('span');
            value.textContent = rating.display || '';
            value.style.cssText = 'margin-right:8px;font-size:1em;vertical-align:middle;';
            if (config.showSourceTooltip !== false) {
                value.title = rating.source;
            }

            container.appendChild(img);
            container.appendChild(value);
        });

        var hasData = container.childElementCount > 0;
        if (!hasData && data && data.message) {
            var hint = document.createElement('span');
            hint.textContent = data.message;
            hint.style.cssText = 'font-size:0.8em;opacity:0.7;';
            container.appendChild(hint);
        }

        // 一条都没有也没有提示语：没什么可显示的，不算失败，也别再重试
        if (container.childElementCount === 0) {
            container.remove();
            setBuiltInHidden(anchor.box || document, 0);
            state.renderedSig = sig;
            return true;
        }

        // 插进去不等于看得见：盒子可能在一个还没显示（或已废弃）的页面里
        if (!isVisible(container)) {
            debug('插入点不可见，放弃这次渲染，稍后重试');
            container.remove();
            return false;
        }

        if (config.hideBuiltInRatings !== false) {
            setBuiltInHidden(anchor.box || document, hasData ? HIDE_HARD : 0);
        }

        state.renderedSig = sig;
        debug('渲染完成', { count: container.childElementCount, box: !!anchor.box });
        return true;
    }

    function clearRenderedContainers() {
        Array.prototype.forEach.call(document.querySelectorAll('.' + CONTAINER_CLASS), function (node) {
            node.remove();
        });
        setBuiltInHidden(document, 0);
        state.renderedItemId = null;
        state.renderedSig = null;
    }

    function warnOnce(itemId, message, extra) {
        if (state.warnedItemId === itemId) {
            return;
        }
        state.warnedItemId = itemId;
        console.warn('[Ratings] ' + message, extra || '');
    }

    /**
     * 数据到手后尝试挂载；挂不上就按 RETRY_DELAYS 重试。
     * 详情页在条目数据加载完后还会重绘一次，首帧插进去的节点可能被丢掉，
     * 这类「数据有、位置没了」的情况全部由这里兜住。
     */
    function tryMount(itemId, attempt) {
        clearTimer('mount');
        if (state.activeItemId !== itemId || currentItemId() !== itemId) {
            return;
        }
        if (state.dataItemId !== itemId || !state.currentData) {
            return;
        }

        state.attempts = attempt;

        var anchor = findAnchor();
        if (render(state.currentData, anchor, itemId)) {
            state.renderedItemId = itemId;
            state.attempts = 0;
            scheduleObserverAutoStop();
            return;
        }

        if (attempt >= MAX_ATTEMPTS) {
            warnOnce(itemId, '多次尝试仍无法把评分插入详情页，请反馈以下信息：', {
                url: location.href,
                boxes: document.querySelectorAll(BOX_SELECTOR).length,
                status: window.jellyfinRatings ? window.jellyfinRatings.status() : null
            });
            setBuiltInHidden(document, 0);
            return;
        }

        var delay = RETRY_DELAYS[Math.min(attempt, RETRY_DELAYS.length - 1)];
        state.timers.mount = window.setTimeout(function () {
            state.timers.mount = null;
            tryMount(itemId, attempt + 1);
        }, delay);
    }

    function startFetch(itemId, background) {
        if (state.activeItemId !== itemId || currentItemId() !== itemId) {
            return;
        }

        abortActiveFetch();
        clearTimer('guard');
        clearTimer('partial');

        var seq = ++state.requestSeq;
        state.pendingItemId = itemId;

        var controller = typeof AbortController === 'function' ? new AbortController() : null;
        state.abortController = controller;

        if (!background) {
            var anchor = findAnchor();
            if (anchor && (state.config || {}).hideBuiltInRatings !== false) {
                setBuiltInHidden(anchor.box || document, HIDE_SOFT);
            }
            // 兜底：接口异常或超时时不能让原生评分一直不可见
            state.timers.guard = window.setTimeout(function () {
                state.timers.guard = null;
                if (state.requestSeq === seq && state.pendingItemId === itemId && !currentContainer()) {
                    setBuiltInHidden(document, 0);
                }
            }, BUILTIN_GUARD_MS);
        }

        debug(background ? '后台校验评分' : '立即并发取数', itemId);

        Promise.all([loadConfig(), fetchRatings(itemId, controller ? controller.signal : null)])
            .then(function (results) {
                if (seq !== state.requestSeq || state.activeItemId !== itemId || currentItemId() !== itemId) {
                    return null;
                }
                var response = results[1];
                if (!response || !response.ok) {
                    debug('数据接口返回非 2xx', response && response.status);
                    return null;
                }
                return response.json();
            })
            .then(function (data) {
                if (seq !== state.requestSeq || state.activeItemId !== itemId || currentItemId() !== itemId) {
                    return;
                }
                state.abortController = null;
                state.pendingItemId = null;
                clearTimer('guard');

                if (!data) {
                    if (!currentContainer()) {
                        setBuiltInHidden(document, 0);
                    }
                    scheduleObserverAutoStop();
                    return;
                }

                state.dataItemId = itemId;
                state.currentData = data;

                if (data.partial === true) {
                    tryMount(itemId, 0);
                    if (!state.partialRefreshed) {
                        state.partialRefreshed = true;
                        state.timers.partial = window.setTimeout(function () {
                            state.timers.partial = null;
                            if (state.activeItemId === itemId && currentItemId() === itemId) {
                                startFetch(itemId, true);
                            }
                        }, PARTIAL_REFRESH_DELAY);
                    }
                    return;
                }

                writeClientCache(itemId, data);
                tryMount(itemId, 0);
            })
            .catch(function (error) {
                if (seq !== state.requestSeq) {
                    return;
                }
                state.abortController = null;
                state.pendingItemId = null;
                clearTimer('guard');
                if (!error || error.name !== 'AbortError') {
                    debug('取数失败', error);
                }
                if (!currentContainer()) {
                    setBuiltInHidden(document, 0);
                }
                scheduleObserverAutoStop();
            });
    }

    function leaveDetailsPage() {
        state.requestSeq++;
        abortActiveFetch();
        clearAllTimers();
        stopObserver();
        clearRenderedContainers();
        state.activeItemId = null;
        state.dataItemId = null;
        state.currentData = null;
        state.partialRefreshed = false;
        state.attempts = 0;
    }

    function enterDetailsPage(itemId) {
        state.requestSeq++;
        abortActiveFetch();
        clearAllTimers();
        clearRenderedContainers();

        state.activeItemId = itemId;
        state.dataItemId = null;
        state.currentData = null;
        state.partialRefreshed = false;
        state.attempts = 0;

        startObserver();

        var cached = readClientCache(itemId);
        if (cached) {
            state.dataItemId = itemId;
            state.currentData = cached.d;
            tryMount(itemId, 0);
            if (!cached.isFresh) {
                startFetch(itemId, true);
            }
            return;
        }

        // 路由切换即刻发起网络请求，不等待 .itemMiscInfo 出现
        startFetch(itemId, false);
    }

    function checkCurrentPage() {
        if (document.hidden) {
            stopObserver();
            return;
        }

        var itemId = currentItemId();
        if (!itemId) {
            if (state.activeItemId !== null || observerActive || currentContainer()) {
                leaveDetailsPage();
            }
            return;
        }

        if (itemId !== state.activeItemId) {
            enterDetailsPage(itemId);
            return;
        }

        // 同一详情页：检查是否被 Jellyfin 重绘清掉了容器
        var box = getActiveDetailsBox();
        var visibleContainer = currentContainer();
        if (state.renderedItemId === itemId && visibleContainer) {
            var containerBox = visibleContainer.closest ? visibleContainer.closest(BOX_SELECTOR) : null;
            if (!box || !containerBox || containerBox === box || isVisible(containerBox)) {
                scheduleObserverAutoStop();
                return;
            }
        }

        dropInvisibleContainers();
        state.renderedItemId = null;
        state.renderedSig = null;

        if (state.dataItemId === itemId && state.currentData) {
            tryMount(itemId, 0);
            return;
        }

        // 正在取数期间如果新锚点刚刚出现，补上软隐藏避免先闪原生评分
        if (state.pendingItemId === itemId) {
            var anchor = findAnchor();
            if (anchor && (state.config || {}).hideBuiltInRatings !== false) {
                setBuiltInHidden(anchor.box || document, HIDE_SOFT);
            }
            return;
        }

        startFetch(itemId, false);
    }

    function scheduleCheck(delay) {
        if (state.timers.scan !== null) {
            return;
        }
        state.timers.scan = window.setTimeout(function () {
            state.timers.scan = null;
            checkCurrentPage();
        }, typeof delay === 'number' ? delay : 60);
    }

    function hookHistoryNavigation() {
        if (!window.history) {
            return;
        }
        ['pushState', 'replaceState'].forEach(function (method) {
            var original = window.history[method];
            if (typeof original !== 'function') {
                return;
            }
            window.history[method] = function () {
                var result = original.apply(this, arguments);
                scheduleCheck(30);
                return result;
            };
        });
    }

    // Jellyfin Web 的视图切换与路由事件
    document.addEventListener('viewshow', function () {
        if (currentItemId()) {
            startObserver();
        }
        scheduleCheck(30);
    });
    document.addEventListener('pageshow', function () {
        if (currentItemId()) {
            startObserver();
        }
        scheduleCheck(30);
    });

    window.addEventListener('hashchange', function () {
        scheduleCheck(20);
    });

    window.addEventListener('popstate', function () {
        scheduleCheck(20);
    });

    document.addEventListener('visibilitychange', function () {
        if (document.hidden) {
            stopObserver();
            clearTimer('scan');
            clearTimer('mount');
        } else if (currentItemId()) {
            startObserver();
            scheduleCheck(60);
        }
    });

    window.jellyfinRatings = {
        version: VERSION,
        status: function () {
            var box = getActiveDetailsBox();
            var container = currentContainer();
            return {
                version: VERSION,
                url: location.href,
                itemId: currentItemId(),
                activeItemId: state.activeItemId,
                boxes: document.querySelectorAll(BOX_SELECTOR).length,
                activeBox: !!box,
                container: !!container,
                containerInActiveBox: !!(box && container && box.contains(container)),
                renderedItemId: state.renderedItemId,
                pendingItemId: state.pendingItemId,
                observerActive: observerActive,
                memoryCacheSize: memoryCache ? memoryCache.size : 0,
                attempts: state.attempts,
                apiBase: apiUrl(API)
            };
        },
        rescan: function () {
            var itemId = currentItemId();
            if (!itemId) {
                leaveDetailsPage();
                return;
            }
            state.activeItemId = null;
            enterDetailsPage(itemId);
        },
        clearClientCache: clearClientCache
    };

    ensureStyle();
    hookHistoryNavigation();
    loadConfig();
    scheduleCheck(0);
    debug('client v' + VERSION + ' 已加载');
})();
