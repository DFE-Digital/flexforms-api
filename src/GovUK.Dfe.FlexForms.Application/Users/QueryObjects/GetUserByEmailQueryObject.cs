using GovUK.Dfe.FlexForms.Application.Common.QueriesObjects;
using GovUK.Dfe.FlexForms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GovUK.Dfe.FlexForms.Application.Users.QueryObjects
{
    public class GetUserByEmailQueryObject(string email, bool includeRole = true) : IQueryObject<User>
    {
        private readonly string _email = email.Trim();

        public IQueryable<User> Apply(IQueryable<User> query)
        {
            var filtered = query.Where(u => u.Email == _email);
            return includeRole ? filtered.Include(u => u.Role) : filtered;
        }
    }
}
