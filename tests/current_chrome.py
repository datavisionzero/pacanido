"""Browser behavior of current Chrome that the bundled Playwright Chromium does not have yet."""

# Current Chrome returns a promise from window.scrollTo and the other scroll methods. A React effect written as
# `useEffect(() => window.scrollTo(0, 0))` then returns that promise, and React calls it as a cleanup function when
# the page changes, which unmounts the whole console ("o is not a function"). Every admin browser test runs with
# this behavior so that such an effect fails here and not only in the reader's browser.
SCROLL_RETURNS_PROMISE = """
for (const target of [window, Element.prototype]) {
  for (const name of ['scroll', 'scrollTo', 'scrollBy']) {
    const original = target[name];
    target[name] = function (...args) { original.apply(this, args); return Promise.resolve(); };
  }
}
"""


def like_current_chrome(page):
    page.add_init_script(SCROLL_RETURNS_PROMISE)
    return page
