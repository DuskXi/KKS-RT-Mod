"""2026-12-12: every sign of a lost graphics device in a game log, counted in one place. A studio run was called clean while its
device had been lost as the bridge stopped: only "device removed, reason" was counted, and that path did not write it."""
import re

SIGNS = (
    ('设备丢失', r'D3D12 device removed, reason'),
    ('关闭时丢失', r"the bridge's stop: the GPU is lost"),
    ('GPU 没做完', r'GPU did not reach fence value'),
    ('光追失败', r'The native bridge failed'),
    ('建设备失败', r'D3D12CreateDevice on .* failed'),
    ('错误码 887A000x', r'0x887A000\d'),
    ('Unity 设备丢失', r'(?:d3d11|D3D11)[^\n]*(?:device (?:lost|removed|hung)|DXGI_ERROR_DEVICE)'),
)


def losses(text):
    """{sign: count} of the signs that appear; empty: a clean run"""
    found = {name: len(re.findall(pattern, text)) for name, pattern in SIGNS}
    return {name: n for name, n in found.items() if n}


def verdict(text):
    """One line for a run's report"""
    found = losses(text)
    return '设备状态：干净，没有任何丢失迹象' if not found else '设备状态：异常！' + '，'.join('%s %d' % x for x in found.items())
