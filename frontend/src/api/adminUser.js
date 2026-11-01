/**
 * 管理控制台账号接口（AdminUsers，全局）：与代理连接账号 /users 完全独立。
 * 仅系统设置页的「管理员账号」区域使用；密码只提交不回显。
 */
import request from './request'

const base = '/admin-users'

/** 管理员账号列表 */
export const listAdminUsers = () => request.get(base)
/** 新增管理员；密码仅提交，接口不返回 */
export const createAdminUser = (data) => request.post(base, data)
/** 编辑管理员；用户名不可改，改名需删除重建 */
export const updateAdminUser = (id, data) => request.put(`${base}/${id}`, data)
/** 删除管理员账号（二次确认） */
export const deleteAdminUser = (id) => request.delete(`${base}/${id}`)
